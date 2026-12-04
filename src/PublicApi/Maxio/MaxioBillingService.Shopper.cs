using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public partial class MaxioBillingService
{
    // ---------------------------------------------------------------- plans

    public Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct) =>
        Run(async t => (IReadOnlyList<PlanDto>)(await LoadPlans(t)).Select(ToPlan).ToList(), ct);

    private async Task<List<Product>> LoadPlans(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await Call(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < PER_PAGE)
            {
                return all;
            }
        }

        throw new BillingException(502, "The plan list exceeded the page ceiling; refusing to answer with a partial list.");
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, null,
            p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    private async Task<Product> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var plan = (await LoadPlans(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(404, $"There is no plan '{handle}' to subscribe to.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var plan = await RequirePlan(planHandle, t);
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        return await WithClaim($"sub:{shopper}:{plan.Handle}", async () =>
        {
            var customerId = await EnsureCustomer(shopper, t);
            var reference = Guid.NewGuid().ToString("N");
            try
            {
                var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = method,
                                    Reference = reference,
                                },
                            },
                        }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e));
                return await ToDto(created.Subscription!, t);
            }
            catch (UnknownOutcomeException ex)
            {
                // Settle: look the subscription up by the reference we sent.
                try
                {
                    var found = await Call<SubscriptionResponse, FindSubscriptionError>(
                        () => _client.Subscriptions.FindSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                            cancellationToken: t),
                        ErrBody);
                    return await ToDto(found.Subscription!, t);
                }
                catch (BillingException b) when (b.StatusCode is 404 or 504 or 502)
                {
                    throw new UnknownOutcomeException(ex);
                }
            }
        });
    }, ct);

    private async Task<int> EnsureCustomer(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomer(shopper, ct);
        if (existing != null)
        {
            return existing.Value;
        }

        return await WithClaim($"cust:{shopper}", async () =>
        {
            var again = await FindCustomer(shopper, ct);
            if (again != null)
            {
                return again.Value;
            }

            var local = shopper.Contains('@') ? shopper.Split('@')[0] : shopper;
            var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var first = parts.Length > 0 ? parts[0] : "Shopper";
            var last = parts.Length > 1 ? parts[1] : "User";
            var email = shopper.Contains('@') ? shopper : $"{Regex.Replace(shopper, "[^A-Za-z0-9._-]", "")}@example.invalid";
            try
            {
                var created = await Call<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(
                        new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = shopper },
                            },
                        }, cancellationToken: ct),
                    ErrBody);
                return created.Customer.Id!.Value;
            }
            catch (UnknownOutcomeException ex)
            {
                var found = await FindCustomer(shopper, ct);
                return found ?? throw new UnknownOutcomeException(ex);
            }
        });
    }

    private async Task<int?> FindCustomer(string shopper, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            return response.Customer.Id;
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- read

    public Task<SubscriptionDto> Get(string shopper, int id, CancellationToken ct) =>
        Run(async t => await ToDto(await LoadOwned(shopper, id, t), t), ct);

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Call(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    private async Task<Subscription> ReadSubOr404(int id, CancellationToken ct)
    {
        try
        {
            return await ReadSub(id, ct);
        }
        catch (BillingException b) when (b.StatusCode == 404)
        {
            throw new BillingException(404, "There is no such subscription.", b);
        }
    }

    private async Task<Subscription> LoadOwned(string shopper, int id, CancellationToken ct)
    {
        var sub = await ReadSubOr404(id, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
        {
            throw new BillingException(404, "There is no such subscription."); // do not reveal that it exists
        }

        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var balance = sub.BalanceInCents;
        if (balance == null && sub.Id != null)
        {
            balance = (await ReadSub(sub.Id.Value, ct)).BalanceInCents; // null is unknown, never "owes nothing"
        }

        if (balance == null)
        {
            throw new BillingException(502, "Maxio did not say what is owed on this subscription.");
        }

        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name,
            balance.Value <= 0, balance.Value, sub.CurrentPeriodEndsAt, sub.CanceledAt, sub.Currency);
    }

    // ---------------------------------------------------------------- lifecycle

    public Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await LoadOwned(shopper, id, t);
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
        {
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be paused.");
        }

        var next = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        if (next != null && next.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
        {
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
        }

        return await WriteSub(id, "pause",
            () => Call<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e)),
            s => Is(s.State, SubscriptionState.OnHold), t);
    }, ct);

    public Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await LoadOwned(shopper, id, t);
        if (!Is(sub.State, SubscriptionState.OnHold))
        {
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {sub.State?.Value}.");
        }

        return await WriteSub(id, "resume",
            () => Call<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e)),
            s => !Is(s.State, SubscriptionState.OnHold), t);
    }, ct);

    public Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await LoadOwned(shopper, id, t);
        if (Is(sub.State, SubscriptionState.Canceled))
        {
            return await ToDto(sub, t); // already what the caller asked for
        }

        return await WriteSub(id, "cancel",
            () => Call<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = id,
                        Body = new CancellationRequest { Subscription = new CancellationOptions() },
                    }, NoRetries, t),
                ErrBody),
            s => Is(s.State, SubscriptionState.Canceled), t);
    }, ct);

    public Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct) => Run(async t =>
    {
        var sub = await LoadOwned(shopper, id, t);
        if (!Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
        {
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {sub.State?.Value}.");
        }

        return await WriteSub(id, "restart",
            () => Call<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
                    }, NoRetries, t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e)),
            s => !Is(s.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded), t);
    }, ct);

    public Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var plan = await RequirePlan(planHandle, t);
        var sub = await LoadOwned(shopper, id, t);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            return await ToDto(sub, t);
        }

        Func<Task<SubscriptionResponse>> call = Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing)
            ? () => Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                        },
                    }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e))
            : () => Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : ErrBody(e));

        return await WriteSub(id, "switch", call,
            s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase), t);
    }, ct);

    // ---------------------------------------------------------------- usage

    public Task<DayUsageDto> Usage(string shopper, int id, string? date, CancellationToken ct) => Run(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        }

        await LoadOwned(shopper, id, t);

        // all components, including archived and no-longer-used ones: a past day may belong to one of them
        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        var result = new List<ComponentUsageDto>();
        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= MAX_PAGES && !complete; page++)
            {
                // The window is widened by a day each side (the API filters on created_at in the site's time zone);
                // the day itself is decided below from each usage's own timestamp.
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u.CreatedAt != null && u.CreatedAt.Value.Date == day.Date))
                {
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u), u.Memo, u.CreatedAt));
                }

                complete = batch.Count < PER_PAGE;
            }

            if (!complete)
            {
                throw new BillingException(502, "The usage list exceeded the page ceiling; refusing to answer with a partial total.");
            }

            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }

        return new DayUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }, ct);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity != null && u.Quantity.TryGetInt(out var i))
        {
            return i;
        }

        if (u.Quantity != null && u.Quantity.TryGetString(out var s)
            && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return 0;
    }
}
