using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionSummary>> ListMineAsync(ClaimsPrincipal caller, CancellationToken callerAborted);

    Task<SubscribeOutcome> SubscribeAsync(ClaimsPrincipal caller, string? planHandle, CancellationToken callerAborted);

    Task<SubscriptionSummary> SwitchPlanAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle, CancellationToken callerAborted);

    Task<SubscriptionSummary> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken callerAborted);
}

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing is stored locally:
/// the Maxio customer is found by its <c>reference</c> (the eShopOnWeb user), and every write is settled
/// against Maxio's own record through <see cref="Converge"/>, so a repeated or interrupted request is
/// answered with the success instead of creating a duplicate.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionBillingService
{
    // States in which the shopper already holds a subscription to a plan (a subscribe is then satisfied).
    private static readonly HashSet<string> HeldStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Pending, SubscriptionState.Assessing,
        SubscriptionState.AwaitingSignup, SubscriptionState.Paused, SubscriptionState.PastDue,
        SubscriptionState.SoftFailure, SubscriptionState.Unpaid,
    };

    // States Maxio accepts a product migration from (rule migrateSubscriptionProduct.5).
    private static readonly HashSet<string> MigratableStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active, SubscriptionState.Trialing,
    };

    // States in which a subscription is already over: a cancel has nothing left to do.
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IPlanCatalog _catalog;
    private readonly ISubscriberResolver _resolver;
    private readonly IMaxioSiteProfile _site;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IPlanCatalog catalog, ISubscriberResolver resolver,
        IMaxioSiteProfile site, Converge converge, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _catalog = catalog;
        _resolver = resolver;
        _site = site;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.RequestBudgetSeconds);
    private TimeSpan SettleBudget => TimeSpan.FromSeconds(_settings.SettleBudgetSeconds);

    // ------------------------------------------------------------------------------------------------
    // GET /api/my-subscriptions
    // ------------------------------------------------------------------------------------------------
    public async Task<IReadOnlyList<SubscriptionSummary>> ListMineAsync(ClaimsPrincipal caller, CancellationToken callerAborted)
    {
        var subscriber = await _resolver.ResolveAsync(caller);
        using var scope = new CallScope(Budget, callerAborted);
        try
        {
            var customer = await FindCustomerAsync(subscriber.Reference, scope.Read);
            if (customer is null)
                return Array.Empty<SubscriptionSummary>();   // a read never creates a customer

            var subscriptions = await ListSubscriptionsAsync(customer.Id!.Value, scope.Read);
            return subscriptions
                .Where(InConfiguredFamily)
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id)
                .Select(ToSummary)
                .ToList();
        }
        catch (Exception ex) when (!callerAborted.IsCancellationRequested)
        {
            throw MaxioFailures.Translate(ex, "ListMySubscriptions", _logger);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // POST /api/subscriptions
    // ------------------------------------------------------------------------------------------------
    public async Task<SubscribeOutcome> SubscribeAsync(ClaimsPrincipal caller, string? planHandle, CancellationToken callerAborted)
    {
        var handle = RequireHandle(planHandle);
        var subscriber = await _resolver.ResolveAsync(caller);
        using var scope = new CallScope(Budget, callerAborted);
        try
        {
            var plan = await _catalog.FindOfferedAsync(handle, scope.Read)
                ?? throw new BillingException(BillingErrorKind.InvalidRequest, $"'{handle}' is not a plan offered by this shop.");

            var customer = await EnsureCustomerAsync(subscriber, scope);
            var customerId = customer.Id!.Value;
            var collectionMethod = await _site.GetInvoiceCollectionMethodAsync(scope.Read);

            var (subscription, created) = await _converge.Once<Subscription>(
                key: $"subscribe:{subscriber.Reference}:{plan.Handle}",
                find: ct => FindHeldSubscriptionAsync(customerId, plan.Handle, ct),
                write: async ct =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // No card is captured by this shop: Maxio invoices the shopper instead.
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        },
                        cancellationToken: ct);
                    var sub = RequireSubscription(response.Subscription, "CreateSubscription");
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {Plan} for customer {CustomerId} ({Reference})",
                        sub.Id, plan.Handle, customerId, subscriber.Reference);
                    return sub;
                },
                isAmbiguous: MaxioFailures.IsAmbiguousOrRefusal,
                waitToken: scope.Read,
                writeToken: scope.Write,
                settleBudget: SettleBudget);

            return new SubscribeOutcome(ToSummary(subscription), created);
        }
        catch (Exception ex) when (!callerAborted.IsCancellationRequested)
        {
            throw MaxioFailures.Translate(ex, "Subscribe", _logger);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // POST /api/subscriptions/{subscriptionId}/switch
    // ------------------------------------------------------------------------------------------------
    public async Task<SubscriptionSummary> SwitchPlanAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle,
        CancellationToken callerAborted)
    {
        var handle = RequireHandle(planHandle);
        var subscriber = await _resolver.ResolveAsync(caller);
        using var scope = new CallScope(Budget, callerAborted);
        try
        {
            var plan = await _catalog.FindOfferedAsync(handle, scope.Read)
                ?? throw new BillingException(BillingErrorKind.InvalidRequest, $"'{handle}' is not a plan offered by this shop.");

            var owned = await ResolveOwnedSubscriptionAsync(subscriber, subscriptionId, scope.Read);
            if (owned.Product?.Handle == plan.Handle)
                return ToSummary(owned);   // already on the requested plan: a repeat of a completed switch

            var state = StateOf(owned);
            if (!MigratableStates.Contains(state))
                throw new BillingException(BillingErrorKind.Conflict,
                    $"Only active subscriptions can switch plans; this subscription is '{state}'.");

            var (subscription, _) = await _converge.Once<Subscription>(
                key: $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return current?.Product?.Handle == plan.Handle ? current : null;
                },
                write: async ct =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = plan.Handle,
                                    // Prorate instead of resetting the period and charging the new plan's full
                                    // price (rules migrateSubscriptionProduct.10/.11).
                                    PreservePeriod = true,
                                },
                            },
                        },
                        cancellationToken: ct);
                    var sub = RequireSubscription(response.Subscription, "MigrateSubscriptionProduct");
                    _logger.LogInformation("Switched Maxio subscription {SubscriptionId} from {FromPlan} to {ToPlan} ({Reference})",
                        subscriptionId, owned.Product?.Handle, plan.Handle, subscriber.Reference);
                    return sub;
                },
                isAmbiguous: MaxioFailures.IsAmbiguousOrRefusal,
                waitToken: scope.Read,
                writeToken: scope.Write,
                settleBudget: SettleBudget);

            return ToSummary(subscription);
        }
        catch (Exception ex) when (!callerAborted.IsCancellationRequested)
        {
            throw MaxioFailures.Translate(ex, "SwitchPlan", _logger);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // POST /api/subscriptions/{subscriptionId}/cancel
    // ------------------------------------------------------------------------------------------------
    public async Task<SubscriptionSummary> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken callerAborted)
    {
        var subscriber = await _resolver.ResolveAsync(caller);
        using var scope = new CallScope(Budget, callerAborted);
        try
        {
            var owned = await ResolveOwnedSubscriptionAsync(subscriber, subscriptionId, scope.Read);
            if (EndedStates.Contains(StateOf(owned)))
                return ToSummary(owned);   // already over: a repeat of a completed cancel

            var (subscription, _) = await _converge.Once<Subscription>(
                key: $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return current is not null && EndedStates.Contains(StateOf(current)) ? current : null;
                },
                write: async ct =>
                {
                    // Immediate cancellation: no schedule fields (rules cancelSubscription.3/.4).
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest
                            {
                                Subscription = new CancellationOptions
                                {
                                    CancellationMessage = "Canceled by the shopper via the eShopOnWeb API.",
                                },
                            },
                        },
                        cancellationToken: ct);
                    var sub = RequireSubscription(response.Subscription, "CancelSubscription");
                    _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} ({Reference})", subscriptionId, subscriber.Reference);
                    return sub;
                },
                isAmbiguous: MaxioFailures.IsAmbiguousOrRefusal,
                waitToken: scope.Read,
                writeToken: scope.Write,
                settleBudget: SettleBudget);

            return ToSummary(subscription);
        }
        catch (Exception ex) when (!callerAborted.IsCancellationRequested)
        {
            throw MaxioFailures.Translate(ex, "CancelSubscription", _logger);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Customer: find-or-create by reference (Maxio allows one customer per reference)
    // ------------------------------------------------------------------------------------------------
    private async Task<Customer> EnsureCustomerAsync(Subscriber subscriber, CallScope scope)
    {
        var (customer, _) = await _converge.Once<Customer>(
            key: $"customer:{subscriber.Reference}",
            find: ct => FindCustomerAsync(subscriber.Reference, ct),
            write: async ct =>
            {
                var response = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = subscriber.FirstName,
                                LastName = subscriber.LastName,
                                Email = subscriber.Email,
                                Reference = subscriber.Reference,
                            },
                        },
                    },
                    cancellationToken: ct);
                var created = response.Customer;
                if (created.Id is null)
                    throw new BillingException(BillingErrorKind.ProviderUnavailable,
                        "The billing provider returned a customer without an id.");
                _logger.LogInformation("Created Maxio customer {CustomerId} for {Reference}", created.Id, subscriber.Reference);
                return created;
            },
            isAmbiguous: MaxioFailures.IsAmbiguousOrRefusal,
            waitToken: scope.Read,
            writeToken: scope.Write,
            settleBudget: SettleBudget);
        return customer;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            // A match must carry the key we asked for.
            return customer.Id is not null && string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase)
                ? customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;   // no customer holds this reference
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Subscriptions
    // ------------------------------------------------------------------------------------------------
    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).OfType<Subscription>().Where(s => s.Id is not null).ToList();
    }

    private async Task<Subscription?> FindHeldSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subscriptions = await ListSubscriptionsAsync(customerId, ct);
        return subscriptions
            .Where(s => s.Product?.Handle == planHandle && HeldStates.Contains(StateOf(s)))
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return response.Subscription;
    }

    /// <summary>
    /// Ownership: the subscription must be one of the caller's Maxio customer's subscriptions, on a product of
    /// the configured family. Anything else is reported as not found — never another shopper's data.
    /// </summary>
    private async Task<Subscription> ResolveOwnedSubscriptionAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(subscriber.Reference, ct);
        if (customer is not null)
        {
            var owned = (await ListSubscriptionsAsync(customer.Id!.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null && InConfiguredFamily(owned))
                return owned;
        }

        _logger.LogWarning("Subscription {SubscriptionId} is not owned by {Reference}", subscriptionId, subscriber.Reference);
        throw new BillingException(BillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private bool InConfiguredFamily(Subscription s)
    {
        var family = s.Product?.ProductFamily?.Handle;
        return family is null || string.Equals(family, _settings.ProductFamilyHandle?.Trim(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------
    private static string RequireHandle(string? planHandle) =>
        string.IsNullOrWhiteSpace(planHandle)
            ? throw new BillingException(BillingErrorKind.InvalidRequest, "planHandle is required.")
            : planHandle.Trim();

    private static Subscription RequireSubscription(Subscription? subscription, string operation) =>
        subscription?.Id is not null
            ? subscription
            : throw new BillingException(BillingErrorKind.ProviderUnavailable,
                $"The billing provider's {operation} response carried no subscription.");

    private static string StateOf(Subscription s) => s.State?.ToString() ?? "unknown";

    private static SubscriptionSummary ToSummary(Subscription s)
    {
        var state = StateOf(s);
        var ended = EndedStates.Contains(state);
        return new SubscriptionSummary(
            Id: s.Id!.Value,
            State: state,
            IsActive: MigratableStates.Contains(state),
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.ToString(),
            // When Maxio will next try to bill; falls back to the end of the current period.
            NextBillingAt: ended ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CreatedAt: s.CreatedAt,
            CanceledAt: s.CanceledAt);
    }
}
