using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using System.Threading;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shopper-facing subscription operations. A shopper only ever reaches their own subscriptions.</summary>
public class SubscriptionService
{
    private readonly MaxioGateway _gateway;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway gateway, PlanCatalog plans, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _plans = plans;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ---- mapping ---------------------------------------------------------------------------------

    public static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value, s.BalanceInCents,
        s.BalanceInCents is null ? null : s.BalanceInCents <= 0,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);

    // ---- ownership -------------------------------------------------------------------------------

    /// <summary>Reads the subscription and requires it to belong to the caller; anything else is a 404.</summary>
    public async Task<Subscription> Owned(int subscriptionId, string user)
    {
        Subscription? s;
        try
        {
            s = (await _gateway.Read((c, o, ct) => c.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, ct))).Subscription;
        }
        catch (BillingFailure f) when (f.Status == 404)
        {
            throw new BillingFailure(404, "Subscription not found.");
        }
        if (s?.Customer?.Reference is null || !string.Equals(s.Customer.Reference, user, StringComparison.Ordinal))
            throw new BillingFailure(404, "Subscription not found.");
        return s;
    }

    // ---- feature 1 -------------------------------------------------------------------------------

    public async Task<ListPlansResponse> ListPlans()
    {
        var (plans, truncated) = await _plans.ListAsync();
        return new ListPlansResponse(plans.Select(PlanCatalog.ToDto).ToList(), truncated);
    }

    // ---- feature 2 -------------------------------------------------------------------------------

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle)
    {
        var plan = await _plans.RequireOffered(planHandle);
        var handle = plan.Handle!;

        var email = (await _users.FindByNameAsync(user))?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingFailure(422, "Your account has no email address, which billing requires.");

        // Claim first (primary-key insert), then the Maxio call: the store refuses a concurrent duplicate.
        var key = $"sub:{user}:{handle}";
        var claim = await _claims.TryClaim(key, _gateway.Token);
        if (claim is null)
        {
            // A claim left Unknown by an earlier ambiguous write is settled here (the sweep).
            var earlier = await _claims.Find(key, _gateway.Token);
            if (earlier is { Status: MaxioClaim.Unknown })
            {
                var (found, miss) = await SettleCreate(earlier.Reference.ToString());
                if (found != null)
                {
                    await _claims.Release(earlier, CancellationToken.None);
                    if (string.Equals(found.Customer?.Reference, user, StringComparison.Ordinal))
                        return ToDto(found);
                }
                else if (miss)
                {
                    await _claims.Release(earlier, CancellationToken.None);
                    claim = await _claims.TryClaim(key, _gateway.Token);
                }
            }
            if (claim is null)
                throw new BillingFailure(409, "A subscription to this plan is already being created.");
        }

        var unknown = false;
        try
        {
            // Customer for this shopper (reference = JWT name).
            Customer? customer = null;
            try
            {
                customer = (await _gateway.Read((c, o, ct) => c.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = user }, o, ct))).Customer;
            }
            catch (BillingFailure f) when (f.Status == 404) { /* new shopper: created with the subscription */ }

            if (customer?.Id is int customerId)
            {
                var existing = await _gateway.Read((c, o, ct) => c.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, o, ct));
                var live = existing.Any(e => e.Subscription?.Product?.Handle == handle
                    && e.Subscription.State != SubscriptionState.Canceled
                    && e.Subscription.State != SubscriptionState.Expired);
                if (live)
                    throw new BillingFailure(409, "You already hold a subscription to this plan.");
            }

            // No card: invoice (or remittance on relationship-invoicing sites) collection.
            var site = (await _gateway.Read((c, o, ct) => c.Sites.ReadSite(o, ct))).Site;
            var collection = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var create = new CreateSubscription
            {
                ProductHandle = handle,
                PaymentCollectionMethod = collection,
                Reference = claim.Reference.ToString()
            };
            if (customer?.Id is int id)
                create = create with { CustomerId = id };
            else
            {
                var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
                create = create with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        FirstName = local,
                        LastName = local,
                        Email = email,
                        Reference = user
                    }
                };
            }

            try
            {
                var created = await _gateway.Write(MaxioErrorKind.Input, (c, o, ct) => c.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = create } }, o, ct));
                return ToDto(created.Subscription!);
            }
            catch (BillingFailure f) when (f.Transport)
            {
                // Unknown outcome: settle it by looking the subscription up by the reference we sent.
                var (found, miss) = await SettleCreate(claim.Reference.ToString());
                if (found != null)
                    return ToDto(found);
                if (miss)
                    throw new BillingFailure(503, "The subscription was not created; please try again.", inner: f);
                unknown = true;
                await _claims.MarkUnknown(claim, CancellationToken.None);
                throw new BillingFailure(409, "The outcome of the subscription request is unknown; it will be settled on the next attempt.", inner: f);
            }
        }
        finally
        {
            if (!unknown)
                await _claims.Release(claim, CancellationToken.None);
        }
    }

    /// <summary>Looks the subscription up by the reference we sent. miss = Maxio says it does not exist.</summary>
    private async Task<(Subscription? Found, bool Miss)> SettleCreate(string reference)
    {
        try
        {
            var r = await _gateway.Read((c, o, ct) => c.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, o, ct));
            return (r.Subscription, r.Subscription is null);
        }
        catch (BillingFailure f) when (f.Status == 404)
        {
            return (null, true);
        }
        catch (BillingFailure)
        {
            return (null, false);
        }
    }

    // ---- feature 3 -------------------------------------------------------------------------------

    public async Task<SubscriptionDto> Get(string user, int id)
    {
        var s = await Owned(id, user);
        if (s.BalanceInCents is null)
            throw new BillingFailure(409, "The balance of this subscription is not available right now.");
        return ToDto(s);
    }

    // ---- features 4, 5, 6 ------------------------------------------------------------------------

    private async Task<SubscriptionDto> Change(string user, int id, Func<Subscription, bool> landed,
        Func<Subscription, Task<Subscription>> act)
    {
        var current = await Owned(id, user);
        try
        {
            return ToDto(await act(current));
        }
        catch (BillingFailure f) when (f.Transport)
        {
            // Unknown outcome: re-read before reporting anything.
            Subscription? now = null;
            try { now = await Owned(id, user); } catch (BillingFailure) { }
            if (now != null && landed(now))
                return ToDto(now);
            throw new BillingFailure(409, "The outcome of the request is unknown; check the subscription before retrying.", inner: f);
        }
    }

    public Task<SubscriptionDto> Pause(string user, int id) =>
        Change(user, id, s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused,
            async s => (await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, o, ct))).Subscription!);

    public Task<SubscriptionDto> Resume(string user, int id) =>
        Change(user, id, s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused,
            async s => (await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, o, ct))).Subscription!);

    public Task<SubscriptionDto> Cancel(string user, int id) =>
        Change(user, id, s => s.State == SubscriptionState.Canceled,
            async s => (await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, o, ct))).Subscription!);

    public Task<SubscriptionDto> Restart(string user, int id) =>
        Change(user, id, s => s.State != SubscriptionState.Canceled,
            async s =>
            {
                if (s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded)
                    throw new BillingFailure(409, "Only a cancelled subscription can be restarted.");
                // Keep what the shopper owes (do not forgive the balance by restarting).
                return (await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest
                        {
                            PreserveBalance = true,
                            Resume = Resume_(new ResumeOptions { RequireResume = false })
                        }
                    }, o, ct))).Subscription!;
            });

    private static MaxioAdvancedBilling.Models.AnyOf.Resume Resume_(ResumeOptions o) =>
        MaxioAdvancedBilling.Models.AnyOf.Resume.ResumeOptions(o);

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle)
    {
        var plan = await _plans.RequireOffered(planHandle);
        var handle = plan.Handle!;
        return await Change(user, id, s => s.Product?.Handle == handle, async s =>
        {
            if (s.Product?.Handle == handle)
                throw new BillingFailure(409, "The subscription is already on this plan.");

            if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
            {
                await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        }
                    }, o, ct));
            }
            else
            {
                // Any other state (including cancelled): an immediate product change.
                await _gateway.Write(MaxioErrorKind.State, (c, o, ct) => c.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, o, ct));
            }

            // Verify the subscriber is on the new plan now (not scheduled for a later renewal).
            var after = await Owned(id, user);
            if (after.Product?.Handle != handle || !string.IsNullOrEmpty(after.NextProductHandle))
                throw new BillingFailure(409, "The plan could not be switched right now.");
            return after;
        });
    }

    // ---- feature 7 -------------------------------------------------------------------------------

    public async Task<UsageResponse> Usage(string user, int id, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingFailure(400, "date is required, as YYYY-MM-DD.");
        await Owned(id, user);

        var components = await _gateway.Read((c, o, ct) => c.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id, InUse = true }, o, ct));
        var metered = components
            .Select(x => x.Component)
            .Where(x => x != null && x.ComponentId != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null)
            .ToList();

        // Both bounds are midnights and the upper one is inclusive: query wide, keep the exact day.
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);

        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var comp in metered)
        {
            var cid = comp!.ComponentId!.Value;
            var items = new List<UsageItemDto>();
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= 50; page++)
            {
                var p = page;
                var usages = await _gateway.Read((c, o, ct) => c.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(cid),
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = 200
                    }, o, ct));
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage?.CreatedAt is not DateTimeOffset at || at.Date != day.Date)
                        continue;
                    var q = QuantityOf(usage.Quantity);
                    total += q;
                    items.Add(new UsageItemDto(usage.Id, q.ToString(CultureInfo.InvariantCulture), usage.Memo, at));
                }
                if (usages.Count < 200) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(cid, comp.ComponentHandle, comp.Name, comp.UnitName, total, items, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
