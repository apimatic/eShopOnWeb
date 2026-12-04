using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDayDto(string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

/// <summary>Shopper-facing subscription operations, and the staff next-billing-date operation.</summary>
public class SubscriptionService
{
    private const int UsagePerPage = 200;
    private const int UsageMaxPages = 25;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, PlanCatalog plans, ClaimStore claims, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _plans = plans;
        _claims = claims;
        _logger = logger;
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await _plans.RequireByHandleAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(shopper, ct);
        var method = await CollectionMethodAsync(ct);

        var claimKey = $"subscribe:{shopper}:{plan.Handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "A subscription to this plan is already being created; retry in a moment.");

        var reference = "eshop-" + Guid.NewGuid().ToString("N");
        var unresolved = false;
        try
        {
            Subscription? created;
            try
            {
                var response = await MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                ProductPricePointId = plan.DefaultPricePointId,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null);
                created = response.Subscription;
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                // The write may have landed: look it up by the reference we sent.
                created = await FindByReferenceAsync(reference, ct);
                if (created is null) { unresolved = true; throw; } // may still have landed: the claim stays until it expires
            }

            if (created?.Id is null)
                throw new BillingException(502, "The billing system did not return the new subscription.");
            _logger.LogInformation("Subscription {SubscriptionId} created on plan {PlanId}", created.Id, plan.Id);
            return ToDto(created);
        }
        finally
        {
            if (!unresolved) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(shopper, ct);
        if (existing is not null) return existing.Value;

        if (!MailAddress.TryCreate(shopper, out var mail) || mail.Address != shopper)
            throw new BillingException(422, "This account has no usable email address, so it cannot be set up for billing.");

        var claimKey = $"customer:{shopper}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            // Someone else is creating this customer right now: wait for it instead of creating a second.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                var made = await FindCustomerAsync(shopper, ct);
                if (made is not null) return made.Value;
            }
            throw new BillingException(409, "Billing setup for this account is already in progress; retry in a moment.");
        }

        try
        {
            try
            {
                var response = await MaxioCall.Run<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = mail.User,
                                LastName = "Shopper",
                                Email = mail.Address,
                                Reference = shopper,
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : null);
                return response.Customer.Id ?? throw new BillingException(502, "The billing system did not return the customer.");
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                var found = await FindCustomerAsync(shopper, ct);
                if (found is not null) return found.Value;
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<int?> FindCustomerAsync(string shopper, CancellationToken ct)
    {
        try
        {
            var r = await MaxioCall.Run(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                null);
            return r.Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// No card is taken, so the collection method must not be automatic. Which methods exist depends on the
    /// site's invoicing architecture, so it is read from the site rather than assumed.
    /// </summary>
    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken ct)
    {
        var site = await MaxioCall.Run(() => _client.Sites.ReadSite(cancellationToken: ct));
        return site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    // ---------------------------------------------------------------- read

    public async Task<SubscriptionDto> GetAsync(string shopper, int subscriptionId, CancellationToken ct) =>
        ToDto(await LoadOwnedAsync(shopper, subscriptionId, ct));

    // ---------------------------------------------------------------- state changes

    public async Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        if (Is(sub, "canceled", "expired"))
            throw new BillingException(409, "A canceled subscription cannot be paused.");
        if (Is(sub, "on_hold", "paused"))
            throw new BillingException(409, "The subscription is already paused.");

        await WriteSettledAsync(id, () => MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null),
            s => Is(s, "on_hold"), ct);
        return await GetAsync(shopper, id, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        if (!Is(sub, "on_hold"))
            throw new BillingException(409, "Only a paused subscription can be resumed.");

        await WriteSettledAsync(id, () => MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null),
            s => !Is(s, "on_hold"), ct);
        return await GetAsync(shopper, id, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        if (Is(sub, "canceled"))
            throw new BillingException(409, "The subscription is already canceled.");

        await WriteSettledAsync(id, () => MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : null),
            s => Is(s, "canceled"), ct);
        return await GetAsync(shopper, id, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(shopper, id, ct);
        if (!Is(sub, "canceled"))
            throw new BillingException(409, "Only a canceled subscription can be restarted.");

        await WriteSettledAsync(id, () => MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    Resume = Resume.Bool(true),
                    PreserveBalance = true, // what the shopper still owes must not be silently cleared
                    IncludeTrial = false,
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null),
            s => !Is(s, "canceled"), ct);
        return await GetAsync(shopper, id, ct);
    }

    public async Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        var target = await _plans.RequireByHandleAsync(planHandle, ct);
        var sub = await LoadOwnedAsync(shopper, id, ct);
        if (string.Equals(sub.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        await WriteSettledAsync(id, () => MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription
                    {
                        ProductHandle = target.Handle,
                        ProductPricePointId = target.DefaultPricePointId,
                        ProductChangeDelayed = false,
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null),
            s => string.Equals(s.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase), ct);

        var after = await LoadOwnedAsync(shopper, id, ct);
        if (!string.Equals(after.Product?.Handle, target.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, "The billing system did not move the subscription to the new plan.");
        return ToDto(after);
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<UsageDayDto> UsageAsync(string shopper, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");

        await LoadOwnedAsync(shopper, id, ct);

        var components = await MaxioCall.Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var result = new List<UsageComponentDto>();
        var truncated = false;

        foreach (var cr in components)
        {
            var c = cr.Component;
            if (c?.ComponentId is null) continue;
            if (c.Kind?.Value != "metered_component") continue;
            var componentId = c.ComponentId.Value;

            // The account's calendar day: dates are sent date-only (the SDK writes the yyyy-MM-dd of the
            // value's own fields, no UTC conversion); until_date is inclusive of its midnight, so the day
            // after is requested and anything not on the picked day is dropped by the offset the site returned.
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);

            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > UsageMaxPages) { truncated = true; break; }
                var usages = await MaxioCall.Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePerPage,
                }, cancellationToken: ct));

                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    if (u is null) continue;
                    // CreatedAt carries the site's own offset: its local date is the account's day.
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, ReadQuantity(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (usages.Count < UsagePerPage) break;
            }

            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, entries.Sum(e => e.Quantity ?? 0), entries));
        }

        return new UsageDayDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal? ReadQuantity(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as a real calendar date YYYY-MM-DD.");

        var sub = await ReadAsync(id, ct);
        if (Is(sub, "canceled", "expired", "failed_to_create"))
            throw new BillingException(409, "A subscription in this state is not billed again.");

        // The account's zone is not on the site: take the offset Maxio itself used on this subscription.
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? sub.CreatedAt)?.Offset;
        if (offset is null)
            throw new BillingException(502, "The billing system did not say which time zone the account uses.");

        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset.Value).DateTime);
        if (day <= today)
            throw new BillingException(422, "The next billing date must be after today.");

        // Noon on the picked day in the account's own zone: safely inside that day.
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset.Value);

        await MaxioCall.Run<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null);

        return ToDto(await ReadAsync(id, ct));
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await MaxioCall.Run(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>A subscription is the caller's when Maxio's customer reference is the caller's identity.</summary>
    private async Task<Subscription> LoadOwnedAsync(string shopper, int id, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    /// <summary>
    /// Runs a write; if the outcome is unknown (connection failed) or Maxio refused because it had already
    /// happened (a resend), re-reads the subscription and settles from what Maxio holds.
    /// </summary>
    private async Task WriteSettledAsync(int id, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> landed, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (BillingException ex) when (IsUnknownOutcome(ex) || ex.StatusCode == 422)
        {
            var now = await ReadAsync(id, ct);
            if (!landed(now)) throw;
        }
    }

    private static bool IsUnknownOutcome(BillingException ex) =>
        ex.InnerException is SdkConnectionException or ResponseDeserializationException { StatusCode: >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices };

    private static bool Is(Subscription s, params string[] states) =>
        s.State?.Value is { } v && states.Contains(v);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents
            ?? throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value,
            s.Product?.Id,
            s.Product?.Handle,
            s.Product?.Name,
            balance <= 0, // owes nothing: no outstanding balance
            balance,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }
}
