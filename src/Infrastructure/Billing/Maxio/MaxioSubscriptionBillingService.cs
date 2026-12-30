using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the system of record.
/// No subscription state is stored locally: the Maxio customer is found by a reference derived from the
/// shopper's identity, and every write is settled against Maxio's own record (find → write → re-find),
/// so double-clicks, caller retries and dropped connections converge on one customer / one subscription.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int CatalogPageSize = 200; // ListProductsForProductFamilyRequest.PerPage is [Maximum(200)]
    internal const int CatalogMaxPages = 5;

    private static readonly SubscriptionState[] ActiveStates =
    [
        SubscriptionState.Active,
        SubscriptionState.Trialing,
        SubscriptionState.Assessing,
        SubscriptionState.SoftFailure,
        SubscriptionState.PastDue,
    ];

    private static readonly SubscriptionState[] SwitchableStates = [SubscriptionState.Active, SubscriptionState.Trialing];

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly MaxioCallGuard _guard;
    private readonly TimeProvider _clock;
    private CatalogCacheEntry? _catalogCache;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger,
        TimeProvider? clock = null)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
        _guard = new MaxioCallGuard(logger);
        _clock = clock ?? TimeProvider.System;
        _collectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod?.Trim(), out var method) ? method : null;
    }

    private readonly CollectionMethod? _collectionMethod;

    // ------------------------------------------------------------------ plans

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
        RunAsync(scope => GetCatalogAsync(scope.Read), cancellationToken);

    private async Task<SubscriptionPlanCatalog> GetCatalogAsync(CancellationToken ct)
    {
        var cached = Volatile.Read(ref _catalogCache);
        if (cached is not null && cached.ExpiresAt > _clock.GetUtcNow()) return cached.Catalog;

        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();

        for (var page = 1; ; page++)
        {
            var items = await _guard.CallAsync("ListProductsForProductFamily",
                token => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = CatalogPageSize },
                    cancellationToken: token),
                ct).ConfigureAwait(false);

            foreach (var product in items.Select(i => i.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle)) continue;
                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle!,
                    string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name!,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard == true));
            }

            if (items.Count < CatalogPageSize) break;   // short or empty page: the end of the list
            if (page >= CatalogMaxPages)
            {
                truncated = true;                      // a full last page at the cap: there may be more
                _logger.LogWarning("Maxio plan catalog exceeded {MaxPlans} products; the plan list is truncated.", CatalogPageSize * CatalogMaxPages);
                break;
            }
        }

        var catalog = new SubscriptionPlanCatalog(plans, truncated);
        if (_settings.CatalogCacheSeconds > 0)
            Volatile.Write(ref _catalogCache, new CatalogCacheEntry(catalog, _clock.GetUtcNow().AddSeconds(_settings.CatalogCacheSeconds)));
        return catalog;
    }

    /// <summary>Enforces that a caller-supplied plan handle is one this application offers (the catalog is the allow-list).</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest, "A plan handle is required.");

        var handle = planHandle.Trim();
        var catalog = await GetCatalogAsync(ct).ConfigureAwait(false);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (catalog.Truncated)
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                    "The plan catalog could not be read completely; please retry later.");
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest,
                $"'{handle}' is not an available subscription plan.");
        }

        if (plan.RequiresPaymentMethod)
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                $"Plan '{handle}' requires a payment method, which this storefront does not collect yet.");

        return plan;
    }

    // ------------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(ShopperIdentity shopper, string planHandle, CancellationToken cancellationToken = default) =>
        RunAsync(async scope =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, scope.Read).ConfigureAwait(false);
            var customer = await EnsureCustomerAsync(shopper, scope).ConfigureAwait(false);
            var customerId = customer.Id!.Value;
            var customerReference = customer.Reference ?? CustomerReferenceFor(shopper);
            var referencePrefix = $"{customerReference}:{plan.Handle}:";
            string? sentReference = null;

            var (subscription, created) = await ConvergeAsync(
                key: $"subscribe|{customerReference}|{plan.Handle}",
                label: "CreateSubscription",
                scope,
                find: async ct => FindActiveOnPlan(await ListSubscriptionsAsync(customerId, ct).ConfigureAwait(false), plan.Handle),
                write: async ct =>
                {
                    // Reference = (customer, plan, attempt#). Concurrent callers of one intent compute the same value;
                    // a re-subscribe after a cancel gets the next number.
                    var existing = await ListSubscriptionsAsync(customerId, ct).ConfigureAwait(false);
                    var ordinal = 1 + existing.Count(s => s.Reference?.StartsWith(referencePrefix, StringComparison.Ordinal) == true);
                    sentReference = referencePrefix + ordinal;

                    var response = await _guard.CallAsync("CreateSubscription",
                        token => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    Reference = sentReference,
                                    PaymentCollectionMethod = _collectionMethod,
                                },
                            },
                        }, cancellationToken: token),
                        ct).ConfigureAwait(false);
                    return RequireSubscription(response, "CreateSubscription");
                },
                reconcile: async ct =>
                    FindActiveOnPlan(await ListSubscriptionsAsync(customerId, ct).ConfigureAwait(false), plan.Handle)
                    ?? (sentReference is null ? null : await FindByReferenceAsync(sentReference, ct).ConfigureAwait(false)))
                .ConfigureAwait(false);

            if (!IsActive(subscription))
            {
                _logger.LogWarning("Maxio subscription {SubscriptionId} for plan {PlanHandle} is in state {State}, not active.",
                    subscription.Id, plan.Handle, subscription.State?.Value);
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                    $"The subscription could not be activated (state '{subscription.State?.Value ?? "unknown"}').");
            }

            _logger.LogInformation("Shopper customer {CustomerId} {Outcome} subscription {SubscriptionId} on plan {PlanHandle}.",
                customerId, created ? "created" : "already had", subscription.Id, plan.Handle);
            return new SubscribeResult(ToDetails(subscription), created);
        }, cancellationToken);

    private static Subscription? FindActiveOnPlan(IReadOnlyList<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => IsActive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        var subscription = await _guard.CallAsync<Subscription?>("FindSubscription", async token =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: token)
                    .ConfigureAwait(false);
                return response.Subscription;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                return null; // 404: no subscription holds that reference
            }
        }, ct).ConfigureAwait(false);

        // A match must carry the key we sent.
        return subscription?.Id is not null && string.Equals(subscription.Reference, reference, StringComparison.Ordinal) ? subscription : null;
    }

    // ------------------------------------------------------------------ customer

    /// <summary>The stable Maxio customer reference for a shopper. Must never change once customers exist.</summary>
    internal static string CustomerReferenceFor(ShopperIdentity shopper) =>
        "eshop:" + shopper.UserName.Trim().ToLowerInvariant();

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await _guard.CallAsync<Customer?>("ReadCustomerByReference", async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token).ConfigureAwait(false);
                return response.Customer;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null; // no customer holds this reference
            }
        }, ct).ConfigureAwait(false);

        // A match must carry the key we look up by — never trust an arbitrary row.
        return customer is { Id: not null } && string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase)
            ? customer
            : null;
    }

    private async Task<Customer> EnsureCustomerAsync(ShopperIdentity shopper, OperationScope scope)
    {
        var reference = CustomerReferenceFor(shopper);
        var email = ResolveEmail(shopper);
        var (firstName, lastName) = NamesFrom(email);

        var (customer, created) = await ConvergeAsync(
            key: "customer|" + reference,
            label: "CreateCustomer",
            scope,
            find: ct => FindCustomerAsync(reference, ct),
            write: async ct =>
            {
                var response = await _guard.CallAsync("CreateCustomer",
                    token => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = email,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: token),
                    ct).ConfigureAwait(false);
                return response.Customer;
            },
            reconcile: ct => FindCustomerAsync(reference, ct)).ConfigureAwait(false);

        if (customer.Id is null)
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                "The billing provider returned a customer without an id.");

        if (created) _logger.LogInformation("Created Maxio customer {CustomerId} for a shopper.", customer.Id);
        return customer;
    }

    private static string ResolveEmail(ShopperIdentity shopper)
    {
        var email = !string.IsNullOrWhiteSpace(shopper.Email) ? shopper.Email!.Trim()
            : shopper.UserName.Contains('@') ? shopper.UserName.Trim()
            : null;
        return email ?? throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest,
            "Your account needs an email address before it can subscribe.");
    }

    /// <summary>eShopOnWeb accounts carry no first/last name; Maxio requires both, so derive them from the email's local part.</summary>
    internal static (string FirstName, string LastName) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        static string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
        return parts.Length switch
        {
            0 => ("eShop", "Shopper"),
            1 => (Title(parts[0]), "Shopper"),
            _ => (Title(parts[0]), Title(parts[^1])),
        };
    }

    // ------------------------------------------------------------------ my subscriptions

    public Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(ShopperIdentity shopper, CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<SubscriptionDetails>>(async scope =>
        {
            var customer = await FindCustomerAsync(CustomerReferenceFor(shopper), scope.Read).ConfigureAwait(false);
            if (customer is null) return Array.Empty<SubscriptionDetails>();   // never create a customer on a read

            var subscriptions = await ListSubscriptionsAsync(customer.Id!.Value, scope.Read).ConfigureAwait(false);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
                .Select(ToDetails)
                .ToList();
        }, cancellationToken);

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _guard.CallAsync("ListCustomerSubscriptions",
            token => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token),
            ct).ConfigureAwait(false);
        return items.Select(i => i.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    // ------------------------------------------------------------------ switch

    public Task<SubscriptionDetails> SwitchPlanAsync(ShopperIdentity shopper, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default) =>
        RunAsync(async scope =>
        {
            var plan = await RequireOfferedPlanAsync(newPlanHandle, scope.Read).ConfigureAwait(false);
            await RequireOwnedSubscriptionAsync(shopper, subscriptionId, scope.Read).ConfigureAwait(false);

            bool IsOnTarget(Subscription s) =>
                string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) && string.IsNullOrEmpty(s.NextProductHandle);

            var (subscription, written) = await ConvergeAsync(
                key: $"subscription|{subscriptionId}",
                label: "UpdateSubscription",
                scope,
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct).ConfigureAwait(false);
                    if (IsOnTarget(current)) return current;   // already on that plan: done
                    if (!SwitchableStates.Any(s => s == current.State))
                        throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Conflict,
                            $"Subscription {subscriptionId} is '{current.State?.Value ?? "unknown"}' and cannot change plans.");
                    return null;
                },
                write: async ct =>
                {
                    var response = await _guard.CallAsync("UpdateSubscription",
                        token => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                // ProductChangeDelayed left unset: the product changes now, not at renewal.
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: token),
                        ct).ConfigureAwait(false);
                    return RequireSubscription(response, "UpdateSubscription");
                },
                reconcile: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct).ConfigureAwait(false);
                    return IsOnTarget(current) ? current : null;
                }).ConfigureAwait(false);

            if (!IsOnTarget(subscription))
            {
                // The write returned without applying the change now; confirm against the record before answering.
                subscription = await ReadSubscriptionAsync(subscriptionId, scope.Read).ConfigureAwait(false);
                if (!IsOnTarget(subscription))
                    throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                        $"The billing provider did not move subscription {subscriptionId} to plan '{plan.Handle}'.");
            }

            _logger.LogInformation("Subscription {SubscriptionId} {Outcome} plan {PlanHandle}.",
                subscriptionId, written ? "switched to" : "was already on", plan.Handle);
            return ToDetails(subscription);
        }, cancellationToken);

    // ------------------------------------------------------------------ cancel

    public Task<SubscriptionDetails> CancelAsync(ShopperIdentity shopper, int subscriptionId, CancellationToken cancellationToken = default) =>
        RunAsync(async scope =>
        {
            await RequireOwnedSubscriptionAsync(shopper, subscriptionId, scope.Read).ConfigureAwait(false);

            static bool IsEnded(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

            var (subscription, written) = await ConvergeAsync(
                key: $"subscription|{subscriptionId}",
                label: "CancelSubscription",
                scope,
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct).ConfigureAwait(false);
                    return IsEnded(current) ? current : null;
                },
                write: async ct =>
                {
                    var response = await _guard.CallAsync("CancelSubscription",
                        token => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest
                            {
                                // No schedule options: Maxio cancels immediately.
                                Subscription = new CancellationOptions { CancellationMessage = "Canceled by the shopper from eShopOnWeb." },
                            },
                        }, cancellationToken: token),
                        ct).ConfigureAwait(false);
                    return RequireSubscription(response, "CancelSubscription");
                },
                reconcile: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct).ConfigureAwait(false);
                    return IsEnded(current) ? current : null;
                }).ConfigureAwait(false);

            if (!IsEnded(subscription))
            {
                subscription = await ReadSubscriptionAsync(subscriptionId, scope.Read).ConfigureAwait(false);
                if (!IsEnded(subscription))
                    throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                        $"The billing provider did not cancel subscription {subscriptionId} (state '{subscription.State?.Value ?? "unknown"}').");
            }

            _logger.LogInformation("Subscription {SubscriptionId} {Outcome}.", subscriptionId, written ? "canceled" : "was already canceled");
            return ToDetails(subscription);
        }, cancellationToken);

    // ------------------------------------------------------------------ shared helpers

    /// <summary>
    /// The caller may only act on subscriptions held by their own Maxio customer. A subscription that is not
    /// theirs is reported exactly like one that does not exist.
    /// </summary>
    private async Task RequireOwnedSubscriptionAsync(ShopperIdentity shopper, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReferenceFor(shopper), ct).ConfigureAwait(false);
        if (customer is not null)
        {
            var subscriptions = await ListSubscriptionsAsync(customer.Id!.Value, ct).ConfigureAwait(false);
            if (subscriptions.Any(s => s.Id == subscriptionId)) return;
        }
        throw new SubscriptionBillingException(SubscriptionBillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _guard.CallAsync("ReadSubscription",
            token => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token),
            ct).ConfigureAwait(false);
        return RequireSubscription(response, "ReadSubscription");
    }

    private Subscription RequireSubscription(SubscriptionResponse response, string operation)
    {
        if (response.Subscription?.Id is not null) return response.Subscription;
        _logger.LogError("Maxio {Operation} returned no subscription in a successful response.", operation);
        throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
            "The billing provider returned an incomplete response.");
    }

    private static bool IsActive(Subscription s) => s.State is { } state && ActiveStates.Any(a => a == state);

    internal static SubscriptionDetails ToDetails(Subscription s)
    {
        var active = IsActive(s);
        return new SubscriptionDetails(
            s.Id!.Value,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.Currency,
            s.State?.Value ?? "unknown",
            active,
            active ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.CanceledAt,
            s.CreatedAt);
    }

    /// <summary>
    /// One intent, one provider record: callers of <paramref name="key"/> take turns in this process; a record
    /// found before writing is the success; after a refusal, transport failure or timeout the provider is
    /// re-read and what it holds is the answer. The write runs on the operation budget, not the caller's
    /// abort token, so a caller hanging up never cuts a write the provider may already be carrying out.
    /// </summary>
    private async Task<(T Value, bool Written)> ConvergeAsync<T>(
        string key,
        string label,
        OperationScope scope,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>> reconcile) where T : class
    {
        using var turn = await _turns.AcquireAsync(key, scope.Read).ConfigureAwait(false);

        if (await find(scope.Read).ConfigureAwait(false) is { } existing) return (existing, false);

        try
        {
            return (await write(scope.Write).ConfigureAwait(false), true);
        }
        catch (Exception ex) when (ex is SubscriptionBillingException || (ex is OperationCanceledException && !scope.Caller.IsCancellationRequested))
        {
            _logger.LogWarning("Maxio {Operation} did not complete cleanly ({Reason}); re-reading provider state.",
                label, ex is SubscriptionBillingException sbe ? sbe.Kind.ToString() : "timed out");

            T? landed = null;
            try
            {
                using var reconcileBudget = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.ReconcileTimeoutSeconds));
                landed = await reconcile(reconcileBudget.Token).ConfigureAwait(false);
            }
            catch (Exception findEx) when (findEx is SubscriptionBillingException or OperationCanceledException)
            {
                _logger.LogWarning("Re-reading provider state after {Operation} failed ({Reason}).", label, findEx.GetType().Name);
            }

            if (landed is not null)
            {
                _logger.LogInformation("Maxio {Operation} was found applied after an unclear outcome.", label);
                return (landed, true);
            }

            if (ex is OperationCanceledException)
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                    "The billing provider did not confirm the change in time. Retrying is safe.", innerException: ex);
            throw;
        }
    }

    /// <summary>Applies the per-request time budget and turns a budget expiry into a retryable failure.</summary>
    private async Task<T> RunAsync<T>(Func<OperationScope, Task<T>> body, CancellationToken caller)
    {
        using var scope = new OperationScope(TimeSpan.FromSeconds(_settings.OperationBudgetSeconds), caller);
        try
        {
            return await body(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                "The billing provider did not respond in time. Retrying is safe.", innerException: ex);
        }
    }

    /// <summary>
    /// Tokens for one API request: <see cref="Read"/> stops at the budget or when the caller goes away;
    /// <see cref="Write"/> stops only at the budget.
    /// </summary>
    private sealed class OperationScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _linked;

        public OperationScope(TimeSpan budget, CancellationToken caller)
        {
            Caller = caller;
            _budget = new CancellationTokenSource(budget);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _budget.Token);
        }

        public CancellationToken Caller { get; }
        public CancellationToken Read => _linked.Token;
        public CancellationToken Write => _budget.Token;

        public void Dispose()
        {
            _linked.Dispose();
            _budget.Dispose();
        }
    }

    private sealed record CatalogCacheEntry(SubscriptionPlanCatalog Catalog, DateTimeOffset ExpiresAt);
}
