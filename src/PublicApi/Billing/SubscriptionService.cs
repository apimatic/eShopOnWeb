using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, decimal Balance,
    long BalanceInCents, bool Paid, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

/// <summary>Shopper subscriptions, with Maxio as the system of record.</summary>
public class SubscriptionService
{
    private const int UsagePerPage = 200;
    private const int UsageMaxPages = 50;

    private readonly MaxioGateway _maxio;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;

    public SubscriptionService(MaxioGateway maxio, PlanCatalog plans, ClaimStore claims, UserManager<ApplicationUser> users)
    {
        _maxio = maxio;
        _plans = plans;
        _claims = claims;
        _users = users;
    }

    private static string StateOf(Subscription s) => s.State?.Value ?? string.Empty;

    public static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto(s.Id ?? 0, StateOf(s), s.Product?.Handle, s.Product?.Name, balance / 100m, balance,
            Paid: balance <= 0, s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // ---- subscribe -------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        var plan = await _plans.RequireByHandleAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(userName, ct);

        var site = await _maxio.RunAsync("ReadSite", t => _maxio.Sdk.Sites.ReadSite(cancellationToken: t), ct);
        var collection = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var claimKey = $"subscribe:{userName}:{plan.Handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw BillingException.Conflict($"A subscription to plan '{plan.Handle}' is already being created for this shopper.");
        try
        {
            var reference = Guid.NewGuid().ToString("N");
            var response = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                "CreateSubscription",
                t => _maxio.Sdk.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
                t => _maxio.Sdk.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t)!,
                ct);
            return ToDto(response.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(userName, ct);
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw BillingException.Unprocessable("This account has no e-mail address, which the billing system requires.");

        var claimKey = $"customer:{userName}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            // another request is creating the same customer: use its result
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            return await FindCustomerAsync(userName, ct)
                ?? throw BillingException.Conflict("The billing profile for this shopper is being created; try again shortly.");
        }

        try
        {
            var local = email.Split('@')[0];
            var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            var first = Capitalise(parts.Length > 0 ? parts[0] : local);
            var last = parts.Length > 1 ? Capitalise(string.Join(' ', parts.Skip(1))) : "Shopper";

            var created = await _maxio.WriteAsync<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                "CreateCustomer",
                t => _maxio.Sdk.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = userName }
                    }
                }, cancellationToken: t),
                e => e.TryGetCustomerErrorResponse1(out var b) ? MaxioGateway.Json(b) : null,
                t => _maxio.Sdk.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: t)!,
                ct);
            return created.Customer.Id ?? throw new BillingException(502, "The billing system did not return the customer id.");
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<int?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var found = await _maxio.RunAsync("ReadCustomerByReference",
                t => _maxio.Sdk.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: t), ct);
            return found.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private static string Capitalise(string s) =>
        s.Length == 0 ? "Shopper" : char.ToUpperInvariant(s[0]) + s[1..];

    // ---- reading ---------------------------------------------------------------------------------

    /// <summary>Reads a subscription and requires it to belong to the caller; foreign and missing both answer 404.</summary>
    public async Task<Subscription> LoadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.RunAsync("ReadSubscription",
                t => _maxio.Sdk.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
            return r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
        }
    }

    public async Task<SubscriptionDto> GetAsync(string userName, int subscriptionId, CancellationToken ct) =>
        ToDto(await LoadOwnedAsync(userName, subscriptionId, ct));

    // ---- pause / resume / cancel / restart -------------------------------------------------------

    private async Task<SubscriptionResponse?> SettleStateAsync(int id, Func<string, bool> accept, CancellationToken ct)
    {
        var s = await ReadAsync(id, ct);
        return accept(StateOf(s)) ? new SubscriptionResponse { Subscription = s } : null;
    }

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        var state = StateOf(sub);
        if (state == "on_hold") throw BillingException.Conflict("The subscription is already paused.");
        if (state is "canceled" or "expired") throw BillingException.Conflict($"A {state} subscription cannot be paused.");

        var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
            "PauseSubscription",
            t => _maxio.Sdk.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleStateAsync(id, s => s == "on_hold", t), ct);
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (StateOf(sub) != "on_hold")
            throw BillingException.Conflict($"Only a paused subscription can be resumed; this one is {StateOf(sub)}.");

        var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
            "ResumeSubscription",
            t => _maxio.Sdk.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleStateAsync(id, s => s != "on_hold", t), ct);
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (StateOf(sub) is "canceled" or "expired")
            throw BillingException.Conflict($"The subscription is already {StateOf(sub)}.");

        var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
            "CancelSubscription",
            t => _maxio.Sdk.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleStateAsync(id, s => s == "canceled", t), ct);
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (StateOf(sub) != "canceled")
            throw BillingException.Conflict($"Only a cancelled subscription can be restarted; this one is {StateOf(sub)}.");
        return ToDto(await ReactivateAsync(id, ct));
    }

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken ct)
    {
        // PreserveBalance: the default reactivation clears the balance, which would make an unpaid
        // subscription look paid.
        var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            "ReactivateSubscription",
            t => _maxio.Sdk.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = Resume.Bool(true) }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleStateAsync(id, s => s != "canceled", t), ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
    }

    // ---- switch plan -----------------------------------------------------------------------------

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string planHandle, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        var plan = await _plans.RequireByHandleAsync(planHandle, ct);
        var state = StateOf(sub);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) && state != "canceled")
            throw BillingException.Conflict($"The subscription is already on plan '{plan.Handle}'.");

        if (state is "active" or "trialing")
        {
            var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                "MigrateSubscriptionProduct",
                t => _maxio.Sdk.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
                t => SettleProductAsync(id, plan.Handle, t), ct);
            return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription."));
        }

        // canceled (or another non-renewing state): the product is changed in place first
        var updated = await UpdateProductAsync(id, plan.Handle, ct);
        if (state != "canceled") return ToDto(updated);

        try
        {
            return ToDto(await ReactivateAsync(id, ct));
        }
        catch (BillingException ex)
        {
            throw new BillingException(ex.StatusCode,
                $"The subscription is now on plan '{plan.Handle}' but could not be restarted: {ex.Message}", ex);
        }
    }

    private async Task<Subscription> UpdateProductAsync(int id, string handle, CancellationToken ct)
    {
        var r = await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            "UpdateSubscription",
            t => _maxio.Sdk.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleProductAsync(id, handle, t), ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system did not return the subscription.");
    }

    private async Task<SubscriptionResponse?> SettleProductAsync(int id, string handle, CancellationToken ct)
    {
        var s = await ReadAsync(id, ct);
        return string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) ? new SubscriptionResponse { Subscription = s } : null;
    }

    // ---- usage for a day -------------------------------------------------------------------------

    public async Task<UsageDayDto> UsageAsync(string userName, int id, DateOnly day, CancellationToken ct)
    {
        await LoadOwnedAsync(userName, id, ct);

        var comps = await _maxio.RunAsync("ListSubscriptionComponents",
            t => _maxio.Sdk.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var truncated = false;
        var result = new List<ComponentUsageDto>();

        foreach (var c in comps.Select(w => w.Component).OfType<SubscriptionComponent>().Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > UsageMaxPages)
                {
                    truncated = true;
                    break;
                }

                var usages = await _maxio.RunAsync("ListUsages", t => _maxio.Sdk.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePerPage,
                }, cancellationToken: t), ct);

                foreach (var item in usages)
                {
                    var u = item.Usage;
                    // until_date is inclusive of midnight: keep only rows of the requested site-local day
                    if (u.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u), u.Memo, u.CreatedAt));
                }

                if (usages.Count < UsagePerPage) break;
            }

            result.Add(new ComponentUsageDto(c.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }

        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        var el = JsonSerializer.SerializeToElement(u.Quantity);
        return el.ValueKind switch
        {
            JsonValueKind.Number => el.GetDecimal(),
            JsonValueKind.String when decimal.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
            _ => 0
        };
    }

    // ---- next billing date (staff) ---------------------------------------------------------------

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!await _plans.IsShopPlanHandleAsync(sub.Product?.Handle, ct))
            throw BillingException.NotFound($"Subscription {id} is not a subscription to one of this shop's plans.");

        var state = StateOf(sub);
        if (state is not ("active" or "trialing" or "past_due" or "soft_failure" or "unpaid"))
            throw BillingException.Conflict($"A {state} subscription is not billed again, so it has no next billing date to set.");
        if (date < DateOnly.FromDateTime(DateTime.UtcNow))
            throw BillingException.BadRequest("The next billing date cannot be in the past.");

        // keep the time of day and offset of the current schedule so a date-only value is not read in another zone
        var current = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt ?? new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var target = new DateTimeOffset(date.Year, date.Month, date.Day, current.Hour, current.Minute, current.Second, current.Offset);

        await _maxio.WriteAsync<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            "UpdateSubscription(next billing)",
            t => _maxio.Sdk.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.Json(b) : null,
            t => SettleBillingDateAsync(id, date, t), ct);

        // the write response does not echo the date: read it back before claiming success
        var after = await ReadAsync(id, ct);
        var billed = after.NextAssessmentAt;
        if (billed == null || DateOnly.FromDateTime(billed.Value.DateTime) != date)
            throw new BillingException(502,
                $"The billing system accepted the request but the next billing date reads {billed:yyyy-MM-dd} instead of {date:yyyy-MM-dd}.");
        return ToDto(after);
    }

    private async Task<SubscriptionResponse?> SettleBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        var s = await ReadAsync(id, ct);
        return s.NextAssessmentAt != null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.DateTime) == date
            ? new SubscriptionResponse { Subscription = s } : null;
    }
}
