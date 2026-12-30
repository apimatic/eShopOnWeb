using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Models = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the billing system of record.
/// Nothing about billing is stored locally; every answer is read from Maxio.
/// </summary>
/// <remarks>
/// Resilience rules applied to every call:
/// <list type="bullet">
/// <item>Reads keep the SDK's retries and run under <see cref="MaxioSettings.CallBudgetSeconds"/>, linked to the caller's abort token.</item>
/// <item>Writes are sent exactly once (<see cref="SendOnce"/>) and run on the budget alone, so a caller hanging up never cuts a write the provider may already have applied.</item>
/// <item>No in-scope Maxio write takes an idempotency key, so each write is reconciled by a read: before the write (a repeat is answered with what already exists), and after a dropped connection, a timeout, or a refusal that may mean "already done".</item>
/// <item>Concurrent writes for one shopper take turns (<see cref="KeyedTurns"/>).</item>
/// </list>
/// </remarks>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Retries off: every Maxio write in this class goes out once.</summary>
    internal static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    public const int PlansPerPage = 200;
    public const int MaxPlanPages = 10;
    private const string CatalogCacheKey = "billing:maxio:plan-catalog";
    private const string CancellationMessage = "Canceled by the customer from eShopOnWeb.";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly TimeSpan _budget;
    private CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _cache = cache;
        _logger = logger;
        _budget = TimeSpan.FromSeconds(_settings.CallBudgetSeconds);
    }

    // ------------------------------------------------------------------ plans

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(CatalogCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await LoadCatalogAsync(cancellationToken);
        if (!catalog.Truncated && _settings.CatalogCacheSeconds > 0)
        {
            _cache.Set(CatalogCacheKey, catalog, TimeSpan.FromSeconds(_settings.CatalogCacheSeconds));
        }

        return catalog;
    }

    private Task<SubscriptionPlanCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.ProductFamilyHandle!.Trim();

        // One budget for the whole page walk.
        return ReadAsync("ListProductsForProductFamily", async token =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxPlanPages)
                {
                    // The last page we read was full and the cap stopped us: the list may be incomplete.
                    truncated = true;
                    _logger.LogWarning("Maxio plan catalog walk stopped at the {MaxPages}-page cap; the catalog is reported as truncated.", MaxPlanPages);
                    break;
                }

                IReadOnlyList<Models.ProductResponse> items;
                try
                {
                    items = await _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + familyHandle,
                            Page = page,
                            PerPage = PlansPerPage,
                        },
                        cancellationToken: token);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogError("Maxio has no product family for the configured Maxio:ProductFamilyHandle (HTTP 404).");
                    throw new BillingException(BillingFailureKind.Configuration,
                        "Subscription plans are unavailable: the configured product family does not exist in the billing system.", ex);
                }

                foreach (var item in items)
                {
                    var product = item?.Product;
                    if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    {
                        continue;
                    }

                    plans.Add(new SubscriptionPlan(
                        product.Handle,
                        string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                        string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                        product.PriceInCents,
                        product.Interval,
                        product.IntervalUnit?.Value,
                        product.RequireCreditCard == true));
                }

                if (items.Count < PlansPerPage)
                {
                    break;
                }
            }

            return new SubscriptionPlanCatalog(plans, truncated);
        }, cancellationToken);
    }

    /// <summary>
    /// Cross-operation invariant: a plan handle sent to subscribe or switch must be one the configured
    /// family offers. Re-reads the catalog once (bypassing the cache) before declaring a handle unknown.
    /// </summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await ListPlansAsync(cancellationToken);
        var plan = catalog.Find(planHandle);
        if (plan is null)
        {
            _cache.Remove(CatalogCacheKey);
            catalog = await ListPlansAsync(cancellationToken);
            plan = catalog.Find(planHandle);
        }

        if (plan is null)
        {
            if (catalog.Truncated)
            {
                throw new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The plan catalog could not be read completely, so the plan could not be verified. Try again later.");
            }

            throw new BillingException(BillingFailureKind.InvalidRequest, $"'{planHandle}' is not an available subscription plan.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailureKind.Rejected,
                $"The '{planHandle}' plan requires a payment method on file, which this API does not collect.");
        }

        return plan;
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionChange> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        planHandle = RequireHandle(planHandle);
        await RequireOfferedPlanAsync(planHandle, cancellationToken);

        return await _turns.Take(customer.Reference, async () =>
        {
            var customerId = await EnsureCustomerAsync(customer, cancellationToken);

            // Repeat check: a live subscription to this plan is the answer to a repeated subscribe.
            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            var onPlan = subscriptions.Where(s => HandleEquals(s.Product?.Handle, planHandle)).ToList();
            if (onPlan.FirstOrDefault(IsLive) is { } live)
            {
                _logger.LogInformation("Subscribe repeat: Maxio customer {CustomerId} already holds live subscription {SubscriptionId} on plan {PlanHandle}; nothing sent.",
                    customerId, live.Id, planHandle);
                return new SubscriptionChange(Map(live)!, Changed: false);
            }

            if (onPlan.FirstOrDefault(s => !IsEnded(s)) is { } pending)
            {
                throw new BillingException(BillingFailureKind.Conflict,
                    $"You already have a subscription to this plan in state '{StateOf(pending)}'. Resolve it before subscribing again.");
            }

            var collectionMethod = await GetCollectionMethodAsync(cancellationToken);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var outcome = await WriteOnceAsync(token => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new Models.CreateSubscriptionRequest
                        {
                            Subscription = new Models.CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No payment method is captured, so the subscription is invoiced rather than
                                // charged automatically (createSubscription.19 / .40).
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    SendOnce,
                    token));

                if (outcome.Response is { } response && Map(response.Subscription) is { } created && HandleEquals(created.PlanHandle, planHandle))
                {
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId} in state {State} ({ElapsedMs} ms).",
                        created.Id, planHandle, customerId, created.State, stopwatch.ElapsedMilliseconds);
                    return new SubscriptionChange(created, Changed: true);
                }

                // Dropped connection, timeout, or an unreadable success: did this write take effect?
                var confirmed = await FindLiveOnPlanAfterWriteAsync(customerId, planHandle);
                if (confirmed is not null)
                {
                    _logger.LogWarning("Maxio CreateSubscription outcome was ambiguous; a follow-up read found subscription {SubscriptionId} on plan {PlanHandle}.", confirmed.Id, planHandle);
                    return new SubscriptionChange(confirmed, Changed: true);
                }

                _logger.LogError(outcome.Failure, "Maxio CreateSubscription outcome is unknown for customer {CustomerId}, plan {PlanHandle}: no subscription found after the write.", customerId, planHandle);
                throw OutcomeUnknown("The subscription request was sent but its outcome could not be confirmed. Check your subscriptions before trying again.", outcome.Failure);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var details = ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : Array.Empty<string>();

                // A refusal may mean a concurrent request already created it: read once more.
                var confirmed = await FindLiveOnPlanAfterWriteAsync(customerId, planHandle);
                if (confirmed is not null)
                {
                    return new SubscriptionChange(confirmed, Changed: false);
                }

                throw FromStatus("CreateSubscription", ex, "The billing system refused to create the subscription.", details);
            }
            catch (SdkException ex)
            {
                throw Translate("CreateSubscription", ex);
            }
        }, cancellationToken);
    }

    private async Task<CustomerSubscription?> FindLiveOnPlanAfterWriteAsync(int customerId, string planHandle)
    {
        // Runs after a write: not tied to the caller's abort token.
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, CancellationToken.None);
        return Map(subscriptions
            .Where(s => HandleEquals(s.Product?.Handle, planHandle) && IsLive(s))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault());
    }

    /// <summary>
    /// The payment collection method a subscription without a payment method must use. The valid value depends
    /// on the site's architecture (createSubscription.1 / .6): <c>remittance</c> on Relationship Invoicing sites,
    /// <c>invoice</c> on statement-based sites. Read from the site once per process.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_collectionMethod is { } known)
        {
            return known;
        }

        var site = await ReadAsync("ReadSite", async token => (await _client.Sites.ReadSite(cancellationToken: token)).Site, cancellationToken);
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        if (site.Test != true)
        {
            _logger.LogWarning("The configured Maxio site is not a test site: subscriptions created here are live.");
        }

        _logger.LogInformation("Maxio site uses {Architecture} invoicing; subscriptions are created with payment collection method {CollectionMethod}.",
            site.RelationshipInvoicingEnabled == true ? "relationship" : "statement-based", method.Value);
        _collectionMethod = method;
        return method;
    }

    // ------------------------------------------------------------------ customer

    /// <summary>
    /// Returns the Maxio customer id for the shopper, creating the customer on first use. One customer per
    /// reference: looked up first, created only when absent, and re-read after an ambiguous or refused create.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return RequireCustomerId(existing);
        }

        try
        {
            var outcome = await WriteOnceAsync(token => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new Models.CreateCustomerRequest
                    {
                        Customer = new Models.CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                SendOnce,
                token));

            if (outcome.Response?.Customer is { Id: int createdId } created && string.Equals(created.Reference, customer.Reference, StringComparison.Ordinal))
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for an eShopOnWeb shopper.", createdId);
                return createdId;
            }

            var confirmed = await FindCustomerAsync(customer.Reference, CancellationToken.None);
            if (confirmed is not null)
            {
                return RequireCustomerId(confirmed);
            }

            _logger.LogError(outcome.Failure, "Maxio CreateCustomer outcome is unknown: no customer found by reference after the write.");
            throw OutcomeUnknown("Your billing account could not be confirmed. Try again shortly.", outcome.Failure);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            // A refusal can mean the reference was taken by a concurrent create: read once more.
            var confirmed = await FindCustomerAsync(customer.Reference, CancellationToken.None);
            if (confirmed is not null)
            {
                return RequireCustomerId(confirmed);
            }

            throw FromStatus("CreateCustomer", ex, "The billing system refused to create your billing account.", CustomerErrorDetails(ex.Error));
        }
        catch (SdkException ex)
        {
            throw Translate("CreateCustomer", ex);
        }
    }

    private Task<Models.Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<Models.Customer?>("ReadCustomerByReference", async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token);

                var customer = response.Customer;
                if (!string.Equals(customer.Reference, reference, StringComparison.Ordinal))
                {
                    // Never treat another customer's record as the shopper's.
                    _logger.LogError("Maxio ReadCustomerByReference returned customer {CustomerId} whose reference does not match the one requested.", customer.Id);
                    throw new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system returned an unexpected customer record.");
                }

                return customer;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Only a 404 means "no customer with this reference"; every other status stands as an error.
                return null;
            }
        }, cancellationToken);

    private int RequireCustomerId(Models.Customer customer)
    {
        if (customer.Id is int id)
        {
            return id;
        }

        _logger.LogError("Maxio returned a customer record without an id.");
        throw new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system returned an incomplete customer record.");
    }

    private static IReadOnlyList<string> CustomerErrorDetails(CreateCustomerError error)
    {
        if (error.TryGetCustomerErrorResponseModel(out var model) && model.Errors is { } errors)
        {
            if (errors.TryGetListOfString(out var list))
            {
                return list;
            }

            if (errors.TryGetCustomerError(out var single) && !string.IsNullOrWhiteSpace(single.Customer))
            {
                return new[] { single.Customer };
            }
        }

        return Array.Empty<string>();
    }

    // ------------------------------------------------------------------ list

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);

        // Read-only: never creates a customer.
        var existing = await FindCustomerAsync(customer.Reference, cancellationToken);
        if (existing is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(RequireCustomerId(existing), cancellationToken);
        return subscriptions
            .Select(Map)
            .OfType<CustomerSubscription>()
            .OrderByDescending(s => s.IsActive)
            .ThenByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    private Task<IReadOnlyList<Models.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<Models.Subscription>>("ListCustomerSubscriptions", async token =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);

            return response
                .Select(r => r?.Subscription)
                .OfType<Models.Subscription>()
                .Where(s => s.Id is not null)
                .ToList();
        }, cancellationToken);

    /// <summary>
    /// Cross-operation invariant: a subscription id sent to switch or cancel must belong to the caller's own
    /// Maxio customer. Anything else is reported as not found, without revealing whether it exists.
    /// </summary>
    private async Task<(int CustomerId, Models.Subscription Subscription)> RequireOwnedSubscriptionAsync(
        BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(customer.Reference, cancellationToken);
        if (existing is null)
        {
            throw SubscriptionNotFound();
        }

        var customerId = RequireCustomerId(existing);
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        var subscription = subscriptions.FirstOrDefault(s => s.Id == subscriptionId) ?? throw SubscriptionNotFound();
        return (customerId, subscription);
    }

    private async Task<Models.Subscription?> FindSubscriptionAfterWriteAsync(int customerId, int subscriptionId)
    {
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, CancellationToken.None);
        return subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
    }

    // ------------------------------------------------------------------ switch

    public async Task<SubscriptionChange> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        newPlanHandle = RequireHandle(newPlanHandle);
        await RequireOfferedPlanAsync(newPlanHandle, cancellationToken);

        return await _turns.Take(customer.Reference, async () =>
        {
            var (customerId, subscription) = await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            if (IsLive(subscription) && HandleEquals(subscription.Product?.Handle, newPlanHandle))
            {
                _logger.LogInformation("Switch repeat: subscription {SubscriptionId} is already on plan {PlanHandle}; nothing sent.", subscriptionId, newPlanHandle);
                return new SubscriptionChange(Map(subscription)!, Changed: false);
            }

            if (!IsLive(subscription))
            {
                throw new BillingException(BillingFailureKind.Conflict,
                    $"Only an active subscription can switch plans; this subscription is '{StateOf(subscription)}'.");
            }

            var previousHandle = subscription.Product?.Handle;
            try
            {
                var outcome = await WriteOnceAsync(token => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new Models.SubscriptionProductMigrationRequest
                        {
                            Migration = new Models.SubscriptionProductMigration
                            {
                                ProductHandle = newPlanHandle,
                                // Prorate within the current period instead of resetting it and charging the
                                // new plan's full price — subscriptions here have no payment method on file.
                                PreservePeriod = true,
                            },
                        },
                    },
                    SendOnce,
                    token));

                if (outcome.Response is { } response && Map(response.Subscription) is { } migrated
                    && migrated.Id == subscriptionId && HandleEquals(migrated.PlanHandle, newPlanHandle))
                {
                    _logger.LogInformation("Switched Maxio subscription {SubscriptionId} from plan {FromPlan} to {ToPlan} (state {State}).",
                        subscriptionId, previousHandle, newPlanHandle, migrated.State);
                    return new SubscriptionChange(migrated, Changed: true);
                }

                var after = await FindSubscriptionAfterWriteAsync(customerId, subscriptionId);
                if (after is not null && HandleEquals(after.Product?.Handle, newPlanHandle))
                {
                    return new SubscriptionChange(Map(after)!, Changed: true);
                }

                _logger.LogError(outcome.Failure, "Maxio MigrateSubscriptionProduct outcome is unknown for subscription {SubscriptionId} → {PlanHandle}.", subscriptionId, newPlanHandle);
                throw OutcomeUnknown("The plan change was sent but its outcome could not be confirmed. Check your subscriptions before trying again.", outcome.Failure);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                var details = ex.Error.TryGetErrorListResponseModel(out var list) ? list.Errors : Array.Empty<string>();

                // "Already on that product" is a refusal that means done: read once more.
                var after = await FindSubscriptionAfterWriteAsync(customerId, subscriptionId);
                if (after is not null && IsLive(after) && HandleEquals(after.Product?.Handle, newPlanHandle))
                {
                    return new SubscriptionChange(Map(after)!, Changed: false);
                }

                throw FromStatus("MigrateSubscriptionProduct", ex, "The billing system refused the plan change.", details);
            }
            catch (SdkException ex)
            {
                throw Translate("MigrateSubscriptionProduct", ex);
            }
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ cancel

    public async Task<SubscriptionChange> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);

        return await _turns.Take(customer.Reference, async () =>
        {
            var (customerId, subscription) = await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            if (IsCanceled(subscription))
            {
                _logger.LogInformation("Cancel repeat: subscription {SubscriptionId} is already canceled; nothing sent.", subscriptionId);
                return new SubscriptionChange(Map(subscription)!, Changed: false);
            }

            if (IsEnded(subscription))
            {
                throw new BillingException(BillingFailureKind.Conflict,
                    $"This subscription has already ended (state '{StateOf(subscription)}') and cannot be canceled.");
            }

            try
            {
                var outcome = await WriteOnceAsync(token => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        // No schedule options: the subscription is canceled immediately.
                        Body = new Models.CancellationRequest
                        {
                            Subscription = new Models.CancellationOptions { CancellationMessage = CancellationMessage },
                        },
                    },
                    SendOnce,
                    token));

                if (outcome.Response is { } response && response.Subscription is { } canceled && canceled.Id == subscriptionId && IsCanceled(canceled))
                {
                    _logger.LogInformation("Canceled Maxio subscription {SubscriptionId}.", subscriptionId);
                    return new SubscriptionChange(Map(canceled)!, Changed: true);
                }

                var after = await FindSubscriptionAfterWriteAsync(customerId, subscriptionId);
                if (after is not null && IsCanceled(after))
                {
                    return new SubscriptionChange(Map(after)!, Changed: true);
                }

                if (outcome.Response?.Subscription is { } answered && answered.Id == subscriptionId)
                {
                    // Maxio accepted the cancel but reports another state; hand back what it says.
                    _logger.LogWarning("Maxio accepted cancel of subscription {SubscriptionId} but reports state {State}.", subscriptionId, StateOf(answered));
                    return new SubscriptionChange(Map(answered)!, Changed: true);
                }

                _logger.LogError(outcome.Failure, "Maxio CancelSubscription outcome is unknown for subscription {SubscriptionId}.", subscriptionId);
                throw OutcomeUnknown("The cancellation was sent but its outcome could not be confirmed. Check your subscriptions before trying again.", outcome.Failure);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                var details = CancelErrorDetails(ex.Error);

                // "Already canceled" is a refusal that means done: read once more.
                var after = await FindSubscriptionAfterWriteAsync(customerId, subscriptionId);
                if (after is not null && IsCanceled(after))
                {
                    return new SubscriptionChange(Map(after)!, Changed: false);
                }

                if (ex.Error.TryGetNoContent(out _))
                {
                    throw SubscriptionNotFound();
                }

                throw FromStatus("CancelSubscription", ex, "The billing system refused to cancel the subscription.", details);
            }
            catch (SdkException ex)
            {
                throw Translate("CancelSubscription", ex);
            }
        }, cancellationToken);
    }

    private static IReadOnlyList<string> CancelErrorDetails(CancelSubscriptionError error)
    {
        if (error.TryGetCancelSubscriptionErrorResponse(out var body))
        {
            if (body.TryGetErrorListResponseModel(out var list))
            {
                return list.Errors;
            }

            if (body.TryGetSingleErrorResponseModel(out var single))
            {
                return new[] { single.Error };
            }
        }

        return Array.Empty<string>();
    }

    // ------------------------------------------------------------------ call plumbing

    /// <summary>
    /// Runs a read (or a read sequence) under the call budget, linked to the caller's token, and converts
    /// every SDK failure into a <see cref="BillingException"/>.
    /// </summary>
    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_budget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded the {BudgetSeconds}s call budget.", operation, _budget.TotalSeconds);
            throw new BillingException(BillingFailureKind.Timeout, "The billing system did not answer in time. Try again shortly.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    /// <summary>
    /// Sends a write once, on the call budget alone (never the caller's abort token). A dropped connection,
    /// a timeout or an exhausted budget is returned as an ambiguous outcome for the caller to reconcile;
    /// every answer from the provider (success or error) passes through unchanged.
    /// </summary>
    private async Task<WriteOutcome<T>> WriteOnceAsync<T>(Func<CancellationToken, Task<T>> call)
        where T : class
    {
        using var budget = new CancellationTokenSource(_budget);
        try
        {
            return new WriteOutcome<T>(await call(budget.Token), null);
        }
        catch (SdkConnectionException ex)
        {
            // Includes SdkTimeoutException.
            return new WriteOutcome<T>(null, ex);
        }
        catch (OperationCanceledException ex)
        {
            return new WriteOutcome<T>(null, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            // The write succeeded on the wire but the body could not be read: reconcile by reading.
            return new WriteOutcome<T>(null, ex);
        }
    }

    private readonly record struct WriteOutcome<T>(T? Response, Exception? Failure) where T : class;

    /// <summary>The one mapping from SDK failure to caller-facing failure kind.</summary>
    private BillingException Translate(string operation, SdkException exception)
    {
        switch (exception)
        {
            case ApiException<RawError> raw:
                return FromStatus(operation, raw, "The billing system rejected the request.", Array.Empty<string>(), raw.Error);
            case ResponseDeserializationException unreadable:
                _logger.LogError(unreadable, "Maxio {Operation} returned HTTP {Status} with a body that could not be read as {TargetType}.",
                    operation, (int)unreadable.StatusCode, unreadable.TargetType.Name);
                return (int)unreadable.StatusCode is >= 400 and < 500 and not 401 and not 403 and not 429
                    ? new BillingException(BillingFailureKind.Rejected, "The billing system rejected the request.", unreadable)
                    : new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system returned a response that could not be processed.", unreadable);
            case ApiException api:
                return FromStatus(operation, api, "The billing system rejected the request.", Array.Empty<string>());
            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new BillingException(BillingFailureKind.Timeout, "The billing system did not answer in time. Try again shortly.", timeout);
            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not reach the billing system.", operation);
                return new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system is unreachable. Try again shortly.", connection);
            case AuthSchemeException auth:
                _logger.LogCritical(auth, "Maxio {Operation} could not authenticate: credentials are missing or unusable.", operation);
                return new BillingException(BillingFailureKind.Configuration, "Billing is not configured correctly.", auth);
            default:
                _logger.LogError(exception, "Maxio {Operation} failed.", operation);
                return new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system request failed.", exception);
        }
    }

    private BillingException FromStatus(string operation, ApiException exception, string refusalMessage, IReadOnlyList<string> details, RawError? raw = null)
    {
        var status = (int)exception.StatusCode;
        switch (status)
        {
            case 401:
            case 403:
                // Our credentials, not the caller's fault.
                _logger.LogCritical("Maxio {Operation} was refused with HTTP {Status}: the API key or site is wrong.", operation, status);
                return new BillingException(BillingFailureKind.Configuration, "Billing is not configured correctly.", exception);
            case 429:
                // Our quota. The 429 body carries Maxio's support tracking reference.
                _logger.LogWarning("Maxio {Operation} was rate limited (HTTP 429): {Body}", operation, SafeRead(raw));
                return new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system is busy. Try again shortly.", exception);
            case 404:
                _logger.LogWarning("Maxio {Operation} answered HTTP 404.", operation);
                return new BillingException(BillingFailureKind.NotFound, "The requested billing record was not found.", exception);
            case 409:
                _logger.LogWarning("Maxio {Operation} answered HTTP 409: {Errors}", operation, string.Join(" | ", details));
                return new BillingException(BillingFailureKind.Conflict, refusalMessage, details, exception);
            case >= 400 and < 500:
                _logger.LogWarning("Maxio {Operation} refused the request with HTTP {Status}: {Errors}", operation, status, string.Join(" | ", details));
                return new BillingException(BillingFailureKind.Rejected, refusalMessage, details, exception);
            default:
                _logger.LogError("Maxio {Operation} failed with HTTP {Status}.", operation, status);
                return new BillingException(BillingFailureKind.ProviderUnavailable, "The billing system is temporarily unavailable. Try again shortly.", exception);
        }
    }

    private static string SafeRead(RawError? raw)
    {
        try
        {
            var text = raw?.ReadAsString() ?? string.Empty;
            return text.Length > 500 ? text[..500] : text;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static BillingException OutcomeUnknown(string message, Exception? cause) =>
        new(BillingFailureKind.OutcomeUnknown, message, cause);

    private static BillingException SubscriptionNotFound() =>
        new(BillingFailureKind.NotFound, "Subscription not found.");

    // ------------------------------------------------------------------ mapping

    private static string RequireHandle(string? handle)
    {
        var trimmed = handle?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
        }

        return trimmed;
    }

    private static bool HandleEquals(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.Ordinal);

    /// <summary>Live = the state a successful subscribe or switch leaves a no-trial subscription in.</summary>
    internal static bool IsLive(Models.Subscription subscription) =>
        subscription.State is { } state && (state == SubscriptionState.Active || state == SubscriptionState.Trialing);

    private static bool IsCanceled(Models.Subscription subscription) =>
        subscription.State is { } state && state == SubscriptionState.Canceled;

    /// <summary>Ended = can never become live again without a new subscription.</summary>
    private static bool IsEnded(Models.Subscription subscription) =>
        subscription.State is { } state
        && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private static string StateOf(Models.Subscription subscription) => subscription.State?.Value ?? "unknown";

    internal static CustomerSubscription? Map(Models.Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var live = IsLive(subscription);
        return new CustomerSubscription(
            id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            StateOf(subscription),
            live,
            live ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            subscription.CurrentPeriodEndsAt,
            subscription.CanceledAt,
            subscription.CreatedAt);
    }
}
