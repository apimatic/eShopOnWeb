using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionDto(
    int Id,
    string State,
    string PlanHandle,
    string? PlanName,
    bool? Paid,
    bool? PaidCheckComplete,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageItemDto(int? ComponentId, string? ComponentHandle, string? ComponentName, string? Unit, string Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record UsageTotalDto(int ComponentId, string? ComponentHandle, string? ComponentName, string? Unit, decimal Quantity);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageTotalDto> Totals, IReadOnlyList<UsageItemDto> Items, bool Truncated);

/// <summary>
/// Shopper subscription features plus the staff next-billing-date change. The Maxio customer standing for a shop
/// user is found by a reference derived from the username and created once (see <see cref="EnsureCustomerAsync"/>).
/// </summary>
public class SubscriptionService
{
    public const string ReferencePrefix = "eshop:";
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _maxio;
    private readonly BillingClaims _claims;
    private readonly PlanCatalog _catalog;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        MaxioCaller maxio,
        BillingClaims claims,
        PlanCatalog catalog,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _maxio = maxio;
        _claims = claims;
        _catalog = catalog;
        _logger = logger;
    }

    public static string ReferenceFor(string username) => ReferencePrefix + username.Trim().ToLowerInvariant();

    // ------------------------------------------------------------------ account link

    /// <summary>
    /// Finds the Maxio customer for the user by reference; creates it only when the lookup comes back empty.
    /// When two first requests race and Maxio refuses one create, the record is re-read by the same reference.
    /// </summary>
    public async Task<int> EnsureCustomerAsync(string username, CancellationToken ct)
    {
        var reference = ReferenceFor(username);
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null) return existing.Value;

        var email = username.Contains('@') ? username.Trim() : username.Trim() + "@example.invalid";
        var local = email[..email.IndexOf('@')];
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                LastName = "Shopper",
                Email = email,
                Reference = reference
            }
        };

        try
        {
            var created = await _maxio.WriteAsync("CreateCustomer",
                t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = body }, cancellationToken: t),
                async t =>
                {
                    var id = await FindCustomerAsync(reference, t);
                    return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id, Reference = reference } };
                }, ct);
            if (created.Customer.Id is { } createdId) return createdId;
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 409 or 400)
        {
            // a refused create: another request created the record first; fall through and re-read it
            _logger.LogWarning("Customer create refused ({Status}); re-reading by reference", ex.StatusCode);
        }

        var found = await FindCustomerAsync(reference, ct);
        if (found is not null) return found.Value;
        throw new BillingException(502, "The billing customer could not be created.");
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _maxio.CallAsync("ReadCustomerByReference",
                t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return response.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await _catalog.RequireByHandleAsync(planHandle, ct);
        var reference = ReferenceFor(username);
        var claimKey = $"subscribe:{reference}:{plan.Handle}";
        await _claims.ClaimAsync(claimKey, "A subscription to this plan is already being created.", ct);
        try
        {
            var customerId = await EnsureCustomerAsync(username, ct);

            var live = await ListLiveSubscriptionsAsync(customerId, ct);
            if (live.Any(s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)))
                throw BillingException.Conflict("You already have a live subscription to this plan.");

            var token = Guid.NewGuid().ToString("N");
            await _claims.SetResultAsync(claimKey, token, ct);

            async Task<SubscriptionResponse> Create(CollectionMethod method) =>
                await _maxio.WriteAsync("CreateSubscription",
                    t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = token
                            }
                        }
                    }, cancellationToken: t),
                    async t => await FindByReferenceAsync(token, t), ct);

            SubscriptionResponse response;
            try
            {
                // no card details are taken: bill by remittance (invoice paid outside the app)
                response = await Create(CollectionMethod.Remittance);
            }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                _logger.LogWarning("Remittance collection refused ({Reason}); retrying with invoice collection", ex.Message);
                response = await Create(CollectionMethod.Invoice);
            }

            var sub = response.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.", true);
            return ToDto(sub, null, null);
        }
        finally
        {
            // the claim covers the request; once it ends the live-subscription check stops a repeat
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string token, CancellationToken ct)
    {
        try
        {
            return await _maxio.CallAsync("FindSubscription",
                t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = token }, cancellationToken: t), ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListLiveSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var live = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var list = await _maxio.CallAsync("ListSubscriptions",
                t => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            foreach (var s in list.Select(r => r.Subscription))
            {
                if (s is null) continue;
                if (s.State is null || s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired) continue;
                live.Add(s);
            }
            if (list.Count < PerPage) return live;
        }
        throw new BillingException(503, "Your subscription list is too long to check right now; try again later.");
    }

    // ------------------------------------------------------------------ read / ownership

    /// <summary>Reads a subscription and requires that it belongs to the caller; anything else is a 404.</summary>
    public async Task<Subscription> GetOwnedAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadAsync(subscriptionId, ct);
        var reference = sub.Customer?.Reference;
        if (reference is null || !string.Equals(reference, ReferenceFor(username), StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _maxio.CallAsync("ReadSubscription",
            t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
        return response.Subscription ?? throw BillingException.NotFound("Subscription not found.");
    }

    public async Task<SubscriptionDto> GetAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(username, subscriptionId, ct);
        var (paid, complete) = await ComputePaidAsync(sub, ct);
        return ToDto(sub, paid, complete);
    }

    /// <summary>
    /// Paid = the shopper owes nothing on the subscription: no balance, no open/pending/processing invoice with an
    /// amount due, and a state that is not past due / unpaid / soft failure. A partial scan never reports true.
    /// </summary>
    private async Task<(bool Paid, bool Complete)> ComputePaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null or > 0) return (false, true);
        var state = sub.State;
        if (state is null || state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid || state == SubscriptionState.SoftFailure)
            return (false, true);

        var id = sub.Id ?? throw new BillingException(502, "Billing provider returned a subscription without an id.");
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var response = await _maxio.CallAsync("ListInvoices",
                t => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = id, Page = p, PerPage = PerPage }, cancellationToken: t), ct);
            foreach (var invoice in response.Invoices)
            {
                var status = invoice.Status;
                if (status is null) return (false, true); // unknown status: do not claim it is settled
                if (status != InvoiceStatus.Open && status != InvoiceStatus.Pending && status != InvoiceStatus.Processing) continue;
                if (!decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0)
                    return (false, true);
            }
            if (response.Invoices.Count < PerPage) return (true, true);
        }
        return (false, false);
    }

    private static SubscriptionDto ToDto(Subscription sub, bool? paid, bool? complete) => new(
        sub.Id ?? 0,
        sub.State?.Value ?? "unknown",
        sub.Product?.Handle ?? string.Empty,
        sub.Product?.Name,
        paid,
        complete,
        sub.NextAssessmentAt,
        sub.CanceledAt);

    // ------------------------------------------------------------------ pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string username, int id, CancellationToken ct) =>
        ChangeAsync(username, id, ct, "pause",
            sub =>
            {
                if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                    throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be paused.");
                if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                    throw BillingException.Conflict("A subscription cannot be paused within 24 hours of its next billing date.");
            },
            (t) => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            sub => sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused);

    public Task<SubscriptionDto> ResumeAsync(string username, int id, CancellationToken ct) =>
        ChangeAsync(username, id, ct, "resume",
            sub =>
            {
                if (sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused)
                    throw BillingException.Conflict($"A subscription that is {sub.State?.Value} is not paused.");
            },
            (t) => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            sub => sub.State != SubscriptionState.OnHold && sub.State != SubscriptionState.Paused);

    public Task<SubscriptionDto> CancelAsync(string username, int id, CancellationToken ct) =>
        ChangeAsync(username, id, ct, "cancel",
            sub =>
            {
                if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
                    throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be cancelled.");
            },
            (t) => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            sub => sub.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string username, int id, CancellationToken ct) =>
        ChangeAsync(username, id, ct, "restart",
            sub =>
            {
                if (sub.State != SubscriptionState.Canceled)
                    throw BillingException.Conflict("Only a cancelled subscription can be restarted.");
            },
            (t) => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true }
            }, cancellationToken: t),
            sub => sub.State != SubscriptionState.Canceled);

    private async Task<SubscriptionDto> ChangeAsync(
        string username, int id, CancellationToken ct, string operation,
        Action<Subscription> precondition,
        Func<CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> landed)
    {
        var claimKey = $"sub:{id}";
        await GetOwnedAsync(username, id, ct);
        await _claims.ClaimAsync(claimKey, "Another change to this subscription is in progress.", ct);
        try
        {
            // re-read under the claim so the state check and the write are not interleaved with another change
            var sub = await GetOwnedAsync(username, id, ct);
            precondition(sub);

            var response = await _maxio.WriteAsync(operation, write,
                async t =>
                {
                    var current = await ReadAsync(id, t);
                    return landed(current) ? new SubscriptionResponse { Subscription = current } : null;
                }, ct);
            return ToDto(response.Subscription ?? await ReadAsync(id, ct), null, null);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    // ------------------------------------------------------------------ switch plan

    public async Task<SubscriptionDto> SwitchAsync(string username, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await _catalog.RequireByHandleAsync(planHandle, ct);
        await GetOwnedAsync(username, id, ct);
        var claimKey = $"sub:{id}";
        await _claims.ClaimAsync(claimKey, "Another change to this subscription is in progress.", ct);
        try
        {
            var sub = await GetOwnedAsync(username, id, ct);
            var wasCanceled = sub.State == SubscriptionState.Canceled;
            if (!wasCanceled && string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw BillingException.Conflict("The subscription is already on this plan.");
            if (sub.State == SubscriptionState.Expired)
                throw BillingException.Conflict("An expired subscription cannot be switched.");

            if (wasCanceled)
            {
                await SwitchCanceledAsync(id, plan, sub, ct);
            }
            else if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                try
                {
                    await MigrateAsync(id, plan, preservePeriod: true, ct);
                }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    _logger.LogWarning("Prorated migration refused ({Reason}); changing product instead", ex.Message);
                    await ChangeProductAsync(id, plan, ct);
                }
            }
            else
            {
                await ChangeProductAsync(id, plan, ct);
            }

            var after = await ReadAsync(id, ct);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "Billing provider accepted the switch but the subscription is not on the new plan.");
            return ToDto(after, null, null);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    /// <summary>A cancelled subscription is put on the new plan and restarted on it.</summary>
    private async Task SwitchCanceledAsync(int id, PlanDto plan, Subscription sub, CancellationToken ct)
    {
        var alreadyOnPlan = string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        if (!alreadyOnPlan)
        {
            try
            {
                await ChangeProductAsync(id, plan, ct);
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 409)
            {
                // the product could not be changed while cancelled: restart first, then migrate
                _logger.LogWarning("Product change on a cancelled subscription refused ({Reason}); restarting first", ex.Message);
                await ReactivateAsync(id, ct);
                await MigrateAsync(id, plan, preservePeriod: true, ct);
                return;
            }
        }
        await ReactivateAsync(id, ct);
    }

    private async Task ReactivateAsync(int id, CancellationToken ct) =>
        await _maxio.WriteAsync("ReactivateSubscription",
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true }
            }, cancellationToken: t),
            async t =>
            {
                var current = await ReadAsync(id, t);
                return current.State != SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = current } : null;
            }, ct);

    private async Task MigrateAsync(int id, PlanDto plan, bool preservePeriod, CancellationToken ct) =>
        await _maxio.WriteAsync("MigrateSubscriptionProduct",
            t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = preservePeriod }
                }
            }, cancellationToken: t),
            async t =>
            {
                var current = await ReadAsync(id, t);
                return string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                    ? new SubscriptionResponse { Subscription = current } : null;
            }, ct);

    private async Task ChangeProductAsync(int id, PlanDto plan, CancellationToken ct) =>
        await _maxio.WriteAsync("UpdateSubscription",
            t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: t),
            async t =>
            {
                var current = await ReadAsync(id, t);
                return string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                    ? new SubscriptionResponse { Subscription = current } : null;
            }, ct);

    // ------------------------------------------------------------------ usage for a day

    public async Task<UsageDayDto> GetUsageAsync(string username, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("The date must be given as YYYY-MM-DD.");

        await GetOwnedAsync(username, id, ct);

        var components = await _maxio.CallAsync("ListSubscriptionComponents",
            t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var metered = components
            .Select(c => c.Component)
            .Where(c => c?.ComponentId is not null
                        && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent))
            .ToList();

        var items = new List<UsageItemDto>();
        var truncated = false;
        foreach (var component in metered)
        {
            var componentId = component!.ComponentId!.Value;
            var capped = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var usages = await _maxio.CallAsync("ListUsages",
                    t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = componentId,
                        // until_date is inclusive of midnight, so ask for the next day and filter to the exact day below
                        SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                        Page = p,
                        PerPage = PerPage
                    }, cancellationToken: t), ct);

                foreach (var usage in usages.Select(u => u.Usage))
                {
                    if (usage?.CreatedAt is not { } created || created.Date != day.Date) continue;
                    items.Add(new UsageItemDto(componentId, usage.ComponentHandle ?? component.ComponentHandle, component.Name,
                        component.UnitName, QuantityText(usage.Quantity), usage.Memo, created));
                }
                if (usages.Count < PerPage) { capped = false; break; }
            }
            truncated |= capped;
        }

        var totals = items
            .GroupBy(i => i.ComponentId!.Value)
            .Select(g => new UsageTotalDto(g.Key, g.First().ComponentHandle, g.First().ComponentName, g.First().Unit,
                g.Sum(i => decimal.TryParse(i.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : 0m)))
            .ToList();

        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), totals, items, truncated);
    }

    private static string QuantityText(Quantity1? quantity)
    {
        if (quantity is null) return "0";
        if (quantity.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        if (quantity.TryGetString(out var s)) return s;
        return "0";
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("The date must be given as YYYY-MM-DD.");

        var sub = await ReadAsync(id, ct);
        if (sub.Customer?.Reference is not { } reference || !reference.StartsWith(ReferencePrefix, StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");

        var claimKey = $"sub:{id}";
        await _claims.ClaimAsync(claimKey, "Another change to this subscription is in progress.", ct);
        try
        {
            sub = await ReadAsync(id, ct);
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw BillingException.Conflict($"A subscription that is {sub.State?.Value} will not be billed, so its next billing date cannot be set.");
            if (sub.CancelAtEndOfPeriod == true)
                throw BillingException.Conflict("The subscription is set to cancel at the end of its period.");
            if (!string.IsNullOrEmpty(sub.SnapDay))
                throw BillingException.Conflict("The subscription bills on a fixed calendar day, so its next billing date cannot be set.");

            var offset = sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
            var nowInSiteZone = DateTimeOffset.UtcNow.ToOffset(offset);
            if (day.Date <= nowInSiteZone.Date)
                throw BillingException.BadRequest("The next billing date must be in the future.");

            // noon on the requested day in the site's zone, so the date is read as that day
            var target = new DateTimeOffset(day.Date.AddHours(12), offset);

            DateTime? Landed(Subscription s) => s.NextAssessmentAt?.Date;
            var response = await _maxio.WriteAsync("UpdateSubscription",
                t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t),
                async t =>
                {
                    var current = await ReadAsync(id, t);
                    return Landed(current) == day.Date ? new SubscriptionResponse { Subscription = current } : null;
                }, ct);

            var after = await ReadAsync(id, ct);
            if (Landed(after) != day.Date)
                throw new BillingException(502, "Billing provider accepted the date but the subscription's next billing date did not change.");
            return ToDto(after, null, null);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }
}
