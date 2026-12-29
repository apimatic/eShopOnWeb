using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CancelRequests = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using CustomerRequests = MaxioAdvancedBilling.Requests.Customers;
using FamilyRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using MigrateRequests = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using SubscriptionRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing. Maxio is the system of record: nothing is stored locally,
/// and every write is settled (find, write once, re-find) so a repeat or a dropped call never duplicates or fails.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Total budget of one endpoint call (all Maxio calls and waits for a turn). Per-attempt timeout is set at registration.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 10;

    // Subscription states in which the shopper holds a subscription; every other (or unknown) state is "ended".
    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        "active", "trialing", "assessing", "pending", "past_due", "soft_failure"
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Settle _settle;
    private readonly string _familyHandle;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Settle settle,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settle = settle;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    // ---- plans -------------------------------------------------------------------------------------------------

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        Guard("list-plans", cancellationToken, async d => await WalkPlans(d.Read));

    private async Task<SubscriptionPlanList> WalkPlans(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= PlanPageCap; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new FamilyRequests.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description,
                    p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize) { complete = true; break; }
        }
        return new SubscriptionPlanList(plans, complete);
    }

    private async Task RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
        var list = await WalkPlans(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (!list.IsComplete)
            throw new BillingException(BillingFailureKind.Unavailable, "The plan list could not be fully read; try again.");
        throw new BillingException(BillingFailureKind.InvalidRequest, $"'{planHandle}' is not a plan this shop offers.");
    }

    // ---- subscribe ---------------------------------------------------------------------------------------------

    public Task<SubscriptionInfo> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken) =>
        Guard("subscribe", cancellationToken, async d =>
        {
            await RequireOfferedPlan(planHandle, d.Read);

            // The customer standing for this user: its own turn, before (never inside) the subscription's.
            var customer = await EnsureCustomer(user, d.Budget);
            var customerId = customer.Id ?? throw new BillingException(BillingFailureKind.Unavailable, "The billing provider returned no customer id.");

            var sub = await _settle.Once($"subscribe:{user.Id}:{planHandle}",
                c => FindSubscription(customerId, s => IsLive(s) && PlanOf(s) == planHandle, c),
                async (once, c) => Unwrap(await _client.Subscriptions.CreateSubscription(
                    new SubscriptionRequests.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Invoice-based collection: no card is captured at signup (no card, no 3-DS); Maxio invoices each period.
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            },
                        },
                    }, once, c)),
                d.Budget);

            return Map(sub);
        });

    // ---- read --------------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken) =>
        Guard<IReadOnlyList<SubscriptionInfo>>("list-subscriptions", cancellationToken, async d =>
        {
            var customer = await FindCustomer(user, d.Read);
            if (customer?.Id is not { } id) return Array.Empty<SubscriptionInfo>(); // never create a customer on a read
            return (await ListSubs(id, d.Read)).Select(Map).ToList();
        });

    // ---- switch ------------------------------------------------------------------------------------------------

    public Task<SubscriptionInfo> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken) =>
        Guard("switch-plan", cancellationToken, async d =>
        {
            await RequireOfferedPlan(newPlanHandle, d.Read);
            var customerId = await RequireOwnership(user, subscriptionId, d.Read);

            var sub = await _settle.Once($"switch:{user.Id}:{subscriptionId}:{newPlanHandle}",
                c => FindSubscription(customerId, s => s.Id == subscriptionId && IsLive(s) && PlanOf(s) == newPlanHandle, c),
                async (once, c) => Unwrap(await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateRequests.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle },
                        },
                    }, once, c)),
                d.Budget);

            return Map(sub);
        });

    // ---- cancel ------------------------------------------------------------------------------------------------

    public Task<SubscriptionInfo> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken cancellationToken) =>
        Guard("cancel", cancellationToken, async d =>
        {
            var customerId = await RequireOwnership(user, subscriptionId, d.Read);

            var sub = await _settle.Once($"cancel:{user.Id}:{subscriptionId}",
                c => FindSubscription(customerId, s => s.Id == subscriptionId && !IsLive(s), c),
                async (once, c) => Unwrap(await _client.SubscriptionStatus.CancelSubscription(
                    new CancelRequests.CancelSubscriptionRequest { SubscriptionId = subscriptionId }, once, c)),
                d.Budget);

            return Map(sub);
        });

    // ---- shared helpers ----------------------------------------------------------------------------------------

    private static string ReferenceFor(SubscriptionUser user) => "eshop-user-" + user.Id;

    private async Task<Customer?> FindCustomer(SubscriptionUser user, CancellationToken ct)
    {
        var reference = ReferenceFor(user);
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new CustomerRequests.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.Ordinal) ? customer : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer for this user yet
        }
    }

    private Task<Customer> EnsureCustomer(SubscriptionUser user, CancellationToken budget) =>
        _settle.Once($"customer:{user.Id}",
            c => FindCustomer(user, c),
            async (once, c) =>
            {
                var local = user.Email.Contains('@') ? user.Email[..user.Email.IndexOf('@')] : user.Email;
                var response = await _client.Customers.CreateCustomer(
                    new CustomerRequests.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                                LastName = "Shopper",
                                Email = user.Email,
                                Reference = ReferenceFor(user),
                            },
                        },
                    }, once, c);
                return response.Customer;
            },
            budget);

    private async Task<IReadOnlyList<Subscription>> ListSubs(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new CustomerRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i.Subscription).OfType<Subscription>().ToList();
    }

    private async Task<Subscription?> FindSubscription(int customerId, Func<Subscription, bool> match, CancellationToken ct) =>
        (await ListSubs(customerId, ct)).FirstOrDefault(match);

    /// <summary>The subscription id in the route must be one the caller's own customer holds.</summary>
    private async Task<int> RequireOwnership(SubscriptionUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(user, ct);
        if (customer?.Id is { } id && (await ListSubs(id, ct)).Any(s => s.Id == subscriptionId)) return id;
        throw new BillingException(BillingFailureKind.NotFound, "Subscription not found.");
    }

    private static Subscription Unwrap(SubscriptionResponse response) =>
        response.Subscription ?? throw new BillingException(BillingFailureKind.Unavailable, "The billing provider returned no subscription.");

    private static bool IsLive(Subscription s) => s.State is { } st && LiveStates.Contains(st.Value);

    private static string? PlanOf(Subscription s) => s.Product?.Handle;

    private static SubscriptionInfo Map(Subscription s) => new(
        s.Id ?? 0,
        s.State?.Value ?? "unknown",
        IsLive(s) && s.State?.Value == "active",
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CanceledAt);

    // ---- one boundary: total budget + one error ladder ---------------------------------------------------------

    private sealed record Deadline(CancellationToken Read, CancellationToken Budget);

    private async Task<T> Guard<T>(string operation, CancellationToken requestAborted, Func<Deadline, Task<T>> body)
    {
        // Reads stop when the caller hangs up; writes run on the budget alone so a hang-up never cuts a write in flight.
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, budget.Token);
        try
        {
            return await body(new Deadline(read.Token, budget.Token));
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Billing {Operation} exceeded its {Budget}s budget.", operation, Budget.TotalSeconds);
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(operation, ex);
        }
    }

    private BillingException Translate(string operation, Exception ex)
    {
        if (ex is ApiException api)
        {
            var status = (int)api.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio {Operation} failed: HTTP {Status} {Detail}", operation, status, detail);
            return status switch
            {
                401 or 403 => new BillingException(BillingFailureKind.Unavailable, "The billing provider is unavailable.", ex),
                429 => new BillingException(BillingFailureKind.Unavailable, "The billing provider is busy; try again shortly.", ex),
                404 => new BillingException(BillingFailureKind.NotFound, "Not found.", ex),
                422 or 400 or 409 => new BillingException(BillingFailureKind.Rejected,
                    string.IsNullOrEmpty(detail) ? "The billing provider rejected the request." : detail, ex),
                _ when ex is ResponseDeserializationException || status >= 500 =>
                    new BillingException(BillingFailureKind.Unavailable, "The billing provider returned an unusable response.", ex),
                _ => new BillingException(BillingFailureKind.Rejected, "The billing provider rejected the request.", ex),
            };
        }

        _logger.LogWarning(ex, "Maxio {Operation} failed without a usable response ({Type}).", operation, ex.GetType().Name);
        return new BillingException(BillingFailureKind.Unavailable,
            ex is AuthSchemeException ? "The billing provider is unavailable." : "The billing provider is unreachable or did not answer in time.", ex);
    }

    private static string Detail(Exception ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => string.Empty,
    };
}
