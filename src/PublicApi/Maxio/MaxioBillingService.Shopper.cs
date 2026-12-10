using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- 1. plans

    private async Task<(List<(MaxioProduct Product, string Brand)> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = await BrandNames(ct);
        var result = new List<(MaxioProduct, string)>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var items = await CallRaw(() => _maxio.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in items)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null) continue;
                if (BrandIdOf(p) is { } bid && brands.TryGetValue(bid, out var name))
                    result.Add((p, name));
            }
            if (items.Count < PerPage) break;
        }
        return (result, truncated);
    }

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        using var cts = Bound(ct, write: false);
        var (plans, truncated) = await OfferedPlans(cts.Token);
        return new PlanListResponse
        {
            Plans = plans.Select(x => ToPlan(x.Product, x.Brand)).OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList(),
            Truncated = truncated,
        };
    }

    /// <summary>A plan handle must be one that GET /api/plans offers.</summary>
    private async Task<MaxioProduct> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await OfferedPlans(ct);
        var hit = plans.FirstOrDefault(x => string.Equals(x.Product.Handle, handle, StringComparison.Ordinal));
        if (hit.Product is null) throw new BillingException(404, $"Plan '{handle}' is not available.");
        return hit.Product;
    }

    // ---------------------------------------------------------------- 2. subscribe

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct, write: true);
        var token = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, token);

        // the customer standing for this shopper
        var customer = await _converge.Once($"customer:{username}",
            async c => await FindCustomer(username, c),
            async c => await CreateCustomer(username, c), token);

        var site = (await CallRaw(() => _maxio.Sites.ReadSite(cancellationToken: token))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"{username}:{plan.Handle}";

        var sub = await _converge.Once($"subscription:{reference}",
            async c => await FindSubscriptionByReference(reference, c),
            async c =>
            {
                var r = await Call<SubscriptionResponse, CreateSubscriptionError>(() => _maxio.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerReference = customer.Reference,
                                Reference = reference,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, cancellationToken: c));
                return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
            }, token);

        if (!Owns(sub, username)) throw new BillingException(409, "That plan reference is already in use.");
        _log.LogInformation("Subscription {SubscriptionId} for {User} on plan {Plan}", sub.Id, username, plan.Handle);
        return ToDto(sub);
    }

    private async Task<Customer?> FindCustomer(string username, CancellationToken ct)
    {
        try
        {
            var r = await CallRaw(() => _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct));
            return r.Customer;
        }
        catch (BillingException ex) when (IsStatus(ex, 404)) { return null; }
    }

    private async Task<Customer> CreateCustomer(string username, CancellationToken ct)
    {
        var email = (await _users.FindByNameAsync(username))?.Email ?? username;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var r = await Call<CustomerResponse, CreateCustomerError>(() => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Shopper",
                    Email = email,
                    Reference = username,
                },
            },
        }, cancellationToken: ct));
        return r.Customer ?? throw new BillingException(502, "Billing provider returned no customer.");
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call<SubscriptionResponse, FindSubscriptionError>(() => _maxio.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct));
            return r.Subscription;
        }
        catch (BillingException ex) when (IsStatus(ex, 404)) { return null; }
    }

    // ---------------------------------------------------------------- 3. subscription page

    public async Task<SubscriptionDto> GetSubscription(string username, int id, CancellationToken ct)
    {
        using var cts = Bound(ct, write: false);
        return ToDto(await OwnedSub(id, username, cts.Token));
    }

    // ---------------------------------------------------------------- 4/5. status changes

    private async Task<SubscriptionDto> Transition(string username, int id, string verb,
        Func<MaxioSubscription, string?> gate, Func<MaxioSubscription, bool> done,
        Func<CancellationToken, Task> write, CancellationToken ct)
    {
        using var cts = Bound(ct, write: true);
        var token = cts.Token;
        var sub = await OwnedSub(id, username, token);
        if (done(sub)) return ToDto(sub);               // already there: the success
        if (gate(sub) is { } why) throw new BillingException(409, why);
        try
        {
            await write(token);
        }
        catch (BillingException ex) when (Unsettled(ex))
        {
            var after = await ReadSub(id, token);       // settle against Maxio's record
            if (done(after)) return ToDto(after);
            throw;
        }
        _log.LogInformation("Subscription {SubscriptionId} {Verb} by {User}", id, verb, username);
        return ToDto(await ReadSub(id, token));
    }

    public Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct) =>
        Transition(username, id, "paused",
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure)
                ? null : $"A subscription that is {s.State?.Value} cannot be paused.",
            s => Is(s, SubscriptionState.OnHold),
            async c => await Call<SubscriptionResponse, PauseSubscriptionError>(() => _maxio.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)), ct);

    public Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct) =>
        Transition(username, id, "resumed",
            s => Is(s, SubscriptionState.OnHold) ? null : $"Only a paused subscription can be resumed (it is {s.State?.Value}).",
            Live,
            async c => await Call<SubscriptionResponse, ResumeSubscriptionError>(() => _maxio.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)), ct);

    public Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct) =>
        Transition(username, id, "canceled",
            s => null,
            s => Is(s, SubscriptionState.Canceled),
            async c => await Call<SubscriptionResponse, CancelSubscriptionError>(() => _maxio.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)), ct);

    public Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct) =>
        Transition(username, id, "restarted",
            s => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded)
                ? null : $"Only a cancelled subscription can be restarted (it is {s.State?.Value}).",
            Live,
            c => Reactivate(id, c), ct);

    private Task Reactivate(int id, CancellationToken c) =>
        Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _maxio.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: c));

    // ---------------------------------------------------------------- 6. switch

    public async Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct, write: true);
        var token = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, token);
        var sub = await OwnedSub(id, username, token);

        bool OnPlan(MaxioSubscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal);

        try
        {
            if (Is(sub, SubscriptionState.OnHold))
            {
                await Call<SubscriptionResponse, ResumeSubscriptionError>(() => _maxio.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token));
                sub = await ReadSub(id, token);
            }

            if (Live(sub))
            {
                if (OnPlan(sub)) return ToDto(sub);   // already switched
                await Migrate(id, plan.Handle!, token);
            }
            else if (Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            {
                // change the product, then restart: it ends active on the new plan
                if (OnPlan(sub))
                {
                    await Reactivate(id, token);
                }
                else
                {
                    try
                    {
                        await Call<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
                            new UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                            }, cancellationToken: token));
                    }
                    catch (BillingException ex) when (ex.StatusCode == 422)
                    {
                        // Maxio refused to change the plan of a cancelled subscription: restart it, then migrate.
                        await Reactivate(id, token);
                        await Migrate(id, plan.Handle!, token);
                        goto done;
                    }
                    await Reactivate(id, token);
                }
            }
            else
            {
                throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched to another plan.");
            }
        }
        catch (BillingException ex) when (Unsettled(ex))
        {
            var after = await ReadSub(id, token);
            if (Live(after) && OnPlan(after)) return ToDto(after);
            throw;
        }

    done:
        _log.LogInformation("Subscription {SubscriptionId} switched to {Plan} by {User}", id, plan.Handle, username);
        return ToDto(await ReadSub(id, token));
    }

    private Task Migrate(int id, string handle, CancellationToken c) =>
        Call<SubscriptionResponse, MigrateSubscriptionProductError>(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle },
                },
            }, cancellationToken: c));

    // ---------------------------------------------------------------- 7. usage for a day

    public async Task<UsageResponse> UsageForDay(string username, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date formatted YYYY-MM-DD.");

        using var cts = Bound(ct, write: false);
        var token = cts.Token;
        await OwnedSub(id, username, token);

        var comps = await CallRaw(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var wrapper in comps)
        {
            var comp = wrapper.Component;
            if (comp?.ComponentId is not { } cid) continue;
            if (comp.Kind != ComponentKind.MeteredComponent && comp.Kind != ComponentKind.PrepaidUsageComponent) continue;

            var row = new ComponentUsageDto { ComponentId = cid, ComponentHandle = comp.ComponentHandle, Name = comp.Name, UnitName = comp.UnitName };
            var complete = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var items = await CallRaw(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = cid,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: token));
                foreach (var item in items)
                {
                    var u = item.Usage;
                    if (u?.CreatedAt is not { } at) continue;
                    // the filters are date-only and the upper bound includes the next midnight: keep the day itself
                    if (DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = QuantityOf(u);
                    row.Usages.Add(new UsageRowDto { UsageId = u.Id ?? 0, RecordedAt = at, Quantity = q, Memo = u.Memo });
                    row.TotalQuantity += q;
                }
                if (items.Count < PerPage) { complete = true; break; }
            }
            if (!complete)
            {
                response.Truncated = true;
                response.IncompleteComponents.Add(cid);
            }
            response.Components.Add(row);
        }
        return response;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0m;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) &&
            decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }
}
