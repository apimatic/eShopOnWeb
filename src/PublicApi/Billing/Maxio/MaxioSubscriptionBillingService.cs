using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioCustomer = MaxioAdvancedBilling.Models.Customer;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing (the system of record).
/// <para>
/// Write discipline: every write goes out exactly once (<see cref="WriteOnce"/>, SDK retries off). Writes that a
/// repeated request must not duplicate are preceded by a read, and a write whose outcome is unknown (timeout,
/// dropped connection, unreadable success body) is settled by one more read — never by a second send.
/// </para>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Passed to every non-GET call so the SDK never resends a write. Reads keep the client's retries.</summary>
    internal static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    /// <summary>Namespaces the Maxio customer reference so other apps on the same site cannot collide with it.</summary>
    internal const string CustomerReferencePrefix = "eshop:";

    private const int PlanPageSize = 200; // Maxio's maximum per_page

    // A new signup is "pending" while Maxio finalizes it. Re-read it a few times so the shopper sees the settled state.
    private static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SettlePollInterval = TimeSpan.FromSeconds(2);

    // States in which a subscription no longer exists for the shopper (Maxio's "end of life" class).
    private static readonly SubscriptionState[] EndOfLifeStates =
    {
        SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate,
        SubscriptionState.OnHold, SubscriptionState.Suspended, SubscriptionState.TrialEnded,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    // The site's collection method, derived once from its architecture and kept for the process lifetime
    // (a failed read is not cached). Site configuration, not per-user state.
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    private TimeSpan RequestBudget => TimeSpan.FromSeconds(_settings.RequestBudgetSeconds);
    private TimeSpan ReconcileBudget => TimeSpan.FromSeconds(_settings.AttemptTimeoutSeconds);

    internal static string CustomerReferenceFor(BillingCustomer customer) =>
        CustomerReferencePrefix + customer.UserName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        return await GuardAsync(async () =>
        {
            using var call = new CallScope(cancellationToken, RequestBudget);
            return await ReadCatalogAsync(call);
        });
    }

    /// <summary>
    /// Walks the configured product family's plans (archived plans excluded) up to the page cap.
    /// The result says when the cap cut it short. Member referenced by the plan's PAGED READS row.
    /// </summary>
    private async Task<PlanCatalog> ReadCatalogAsync(CallScope call)
    {
        var plans = new List<SubscriptionPlan>();
        var family = "handle:" + _settings.ProductFamilyHandle!.Trim();

        for (var page = 1; ; page++)
        {
            var pageNumber = page;
            IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> items;
            try
            {
                items = await ReadAsync("ListProductsForProductFamily", call, async token =>
                {
                    try
                    {
                        return await _client.ProductFamilies.ListProductsForProductFamily(
                            new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = pageNumber, PerPage = PlanPageSize },
                            cancellationToken: token);
                    }
                    catch (ApiException<ListProductsForProductFamilyError> ex)
                    {
                        throw MaxioCallFailure.Answered(ex.StatusCode, ex.Error.Match(
                            onString: message => new[] { message },
                            otherwise: raw => MessagesFrom(raw)), ex);
                    }
                });
            }
            catch (MaxioCallFailure failure) when (failure.Status == HttpStatusCode.NotFound)
            {
                _logger.LogCritical("Maxio product family configured as Maxio:ProductFamilyHandle was not found on the site.");
                throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: failure);
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents is long cents ? cents / 100m : null,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
                return new PlanCatalog(plans, IsTruncated: false);

            if (page >= _settings.MaxPlanPages)
            {
                _logger.LogWarning("Maxio plan catalog read stopped at the {MaxPages}-page cap; the plan list is marked truncated.", _settings.MaxPlanPages);
                return new PlanCatalog(plans, IsTruncated: true);
            }
        }
    }

    /// <summary>Cross-operation invariant: a plan handle a caller sends must be one the family list returned.</summary>
    private static SubscriptionPlan RequireOfferedPlan(PlanCatalog catalog, string planHandle)
    {
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null)
            return plan;
        if (catalog.IsTruncated)
            throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                "The plan catalog could not be fully verified. Please try again later.");
        throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, $"Plan '{planHandle}' is not offered.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken) =>
        GuardAsync(() => SubscribeCoreAsync(customer, planHandle, cancellationToken));

    private async Task<SubscribeResult> SubscribeCoreAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");

        using var call = new CallScope(cancellationToken, RequestBudget);
        var plan = RequireOfferedPlan(await ReadCatalogAsync(call), planHandle);
        var reference = CustomerReferenceFor(customer);

        // Two copies of the same shopper's subscribe (a double-click) take turns, so the second one sees the first's result.
        return await _turns.TakeAsync(reference, async () =>
        {
            var maxioCustomer = await EnsureCustomerAsync(customer, reference, call);
            var customerId = maxioCustomer.Id!.Value;

            // Repeat check: a live subscription to the requested plan is the answer.
            var existing = FindLiveOnPlan(await ListSubscriptionsAsync(customerId, call), plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: customer {CustomerId} already holds subscription {SubscriptionId} on plan {PlanHandle}.",
                    customerId, existing.Id, plan.Handle);
                return new SubscribeResult(ToInfo(await SettleAsync(existing, call)), Created: false);
            }

            var collectionMethod = await GetCollectionMethodAsync(call);

            try
            {
                var created = await WriteAsync("CreateSubscription", call, async token =>
                {
                    try
                    {
                        return await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                                {
                                    Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                                    {
                                        ProductHandle = plan.Handle,
                                        CustomerId = customerId,
                                        // Shoppers subscribe without card capture: bill by invoice instead of charging a card.
                                        PaymentCollectionMethod = collectionMethod,
                                    },
                                },
                            },
                            requestOptions: WriteOnce,
                            cancellationToken: token);
                    }
                    catch (ApiException<CreateSubscriptionError> ex)
                    {
                        throw MaxioCallFailure.Answered(ex.StatusCode, ex.Error.Match(
                            onErrorListResponseModel: body => body.Errors,
                            otherwise: raw => MessagesFrom(raw)), ex);
                    }
                });

                var subscription = created.Subscription;
                if (subscription?.Id is null)
                    throw MaxioCallFailure.UnreadableSuccess("CreateSubscription returned no subscription.");

                _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}; state {State}.",
                    subscription.Id, customerId, plan.Handle, subscription.State?.Value);
                return new SubscribeResult(ToInfo(await SettleAsync(subscription, call)), Created: true);
            }
            catch (MaxioCallFailure failure) when (failure.OutcomeUnknown || failure.SaysAlreadyExistsOrInProgress)
            {
                // Did THIS write land? Look for the live subscription to the requested plan.
                var landed = await TryReconcileAsync("CreateSubscription", async reconcile =>
                    FindLiveOnPlan(await ListSubscriptionsAsync(customerId, reconcile), plan.Handle));
                if (landed is not null)
                {
                    _logger.LogWarning("CreateSubscription outcome settled by read: subscription {SubscriptionId} exists.", landed.Id);
                    return new SubscribeResult(ToInfo(landed), Created: true);
                }
                throw Translate(failure, "subscribe");
            }
        }, call.ReadToken);
    }

    /// <summary>
    /// Finds the shopper's Maxio customer by reference, creating it once when absent. Idempotent: the reference is
    /// unique per customer at Maxio, and an ambiguous create is settled by reading the reference again.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingCustomer customer, string reference, CallScope call)
    {
        var found = await FindCustomerAsync(reference, call);
        if (found is not null)
            return found;

        try
        {
            var created = await WriteAsync("CreateCustomer", call, async token =>
            {
                try
                {
                    return await _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                            {
                                Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                                {
                                    FirstName = FirstNameFor(customer),
                                    LastName = "eShopOnWeb",
                                    Email = customer.Email,
                                    Reference = reference,
                                },
                            },
                        },
                        requestOptions: WriteOnce,
                        cancellationToken: token);
                }
                catch (ApiException<CreateCustomerError> ex)
                {
                    throw MaxioCallFailure.Answered(ex.StatusCode, ex.Error.Match(
                        onCustomerErrorResponseModel: body => MessagesFrom(body),
                        otherwise: raw => MessagesFrom(raw)), ex);
                }
            });

            if (created.Customer.Id is null)
                throw MaxioCallFailure.UnreadableSuccess("CreateCustomer returned no customer id.");
            _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", created.Customer.Id, reference);
            return created.Customer;
        }
        catch (MaxioCallFailure failure) when (failure.OutcomeUnknown || failure.Status == HttpStatusCode.UnprocessableEntity)
        {
            // A 422 may be "reference already taken" (a concurrent create from another instance); a timeout may have landed.
            var again = await TryReconcileAsync("CreateCustomer", reconcile => FindCustomerAsync(reference, reconcile));
            if (again is not null)
            {
                _logger.LogWarning("CreateCustomer outcome settled by read: customer {CustomerId} exists for reference {Reference}.", again.Id, reference);
                return again;
            }
            throw Translate(failure, "create the billing customer");
        }
    }

    /// <summary>
    /// The collection method for card-less signups, from the site's architecture: Relationship Invoicing sites take
    /// <c>remittance</c>, statement-based sites take <c>invoice</c>. Neither charges a card automatically; the shopper is invoiced.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CallScope call)
    {
        if (_collectionMethod is { } cached)
            return cached;

        await _siteGate.WaitAsync(call.ReadToken);
        try
        {
            if (_collectionMethod is { } loaded)
                return loaded;

            var site = await ReadAsync("ReadSite", call, token => _client.Sites.ReadSite(cancellationToken: token));
            var method = site.Site.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                null => throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable."),
            };
            _logger.LogInformation("Maxio site architecture read: subscriptions use '{CollectionMethod}' collection.", method.Value);
            _collectionMethod = method;
            return method;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CallScope call)
    {
        try
        {
            var response = await ReadAsync("ReadCustomerByReference", call, token =>
                _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: token));
            if (response.Customer.Id is null)
                throw MaxioCallFailure.UnreadableSuccess("ReadCustomerByReference returned no customer id.");
            return response.Customer;
        }
        catch (MaxioCallFailure failure) when (failure.Status == HttpStatusCode.NotFound)
        {
            return null; // only an explicit 404 means "no such customer" — never a parse failure or another status
        }
    }

    private Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListSubscriptionsAsync(int customerId, CallScope call) =>
        ReadAsync("ListCustomerSubscriptions", call, token =>
            _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));

    private static MaxioSubscription? FindLiveOnPlan(IEnumerable<MaxioAdvancedBilling.Models.SubscriptionResponse> subscriptions, string planHandle) =>
        subscriptions
            .Select(r => r.Subscription)
            .Where(s => s?.Id is not null
                        && IsLive(s)
                        && string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s!.Id)
            .FirstOrDefault();

    // ---------------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken) =>
        GuardAsync(() => ListMySubscriptionsCoreAsync(customer, cancellationToken));

    private async Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsCoreAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        using var call = new CallScope(cancellationToken, RequestBudget);
        var maxioCustomer = await FindCustomerAsync(CustomerReferenceFor(customer), call);
        if (maxioCustomer is null)
            return Array.Empty<SubscriptionInfo>();

        var subscriptions = await ListSubscriptionsAsync(maxioCustomer.Id!.Value, call);
        return subscriptions
            .Select(r => r.Subscription)
            .Where(s => s?.Id is not null)
            .OrderByDescending(s => s!.Id)
            .Select(s => ToInfo(s!))
            .ToList();
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionInfo> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken) =>
        GuardAsync(() => SwitchPlanCoreAsync(customer, subscriptionId, newPlanHandle, cancellationToken));

    private async Task<SubscriptionInfo> SwitchPlanCoreAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newPlanHandle))
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "The new plan's handle is required.");

        using var call = new CallScope(cancellationToken, RequestBudget);
        var reference = CustomerReferenceFor(customer);
        await RequireOwnedSubscriptionAsync(reference, subscriptionId, call);
        var plan = RequireOfferedPlan(await ReadCatalogAsync(call), newPlanHandle);

        return await _turns.TakeAsync(reference, async () =>
        {
            var current = await ReadSubscriptionAsync(subscriptionId, call);

            // Repeat: already on the target plan — that is the answer.
            if (IsLive(current) && string.Equals(current.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                return ToInfo(current);

            if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
                throw new SubscriptionBillingException(BillingFailureKind.Conflict,
                    $"Subscription {subscriptionId} is '{current.State?.Value ?? "unknown"}'; only active or trialing subscriptions can change plans.");

            try
            {
                var migrated = await WriteAsync("MigrateSubscriptionProduct", call, async token =>
                {
                    try
                    {
                        return await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new MaxioAdvancedBilling.Models.SubscriptionProductMigrationRequest
                                {
                                    Migration = new MaxioAdvancedBilling.Models.SubscriptionProductMigration
                                    {
                                        ProductHandle = plan.Handle,
                                        // Keep the current billing period and prorate, rather than resetting it and charging
                                        // the full new price immediately.
                                        PreservePeriod = true,
                                    },
                                },
                            },
                            requestOptions: WriteOnce,
                            cancellationToken: token);
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex)
                    {
                        throw MaxioCallFailure.Answered(ex.StatusCode, ex.Error.Match(
                            onErrorListResponseModel: body => body.Errors,
                            otherwise: raw => MessagesFrom(raw)), ex);
                    }
                });

                var subscription = migrated.Subscription;
                if (subscription?.Id is null)
                    throw MaxioCallFailure.UnreadableSuccess("MigrateSubscriptionProduct returned no subscription.");
                _logger.LogInformation("Switched Maxio subscription {SubscriptionId} from {FromPlan} to {ToPlan}.",
                    subscriptionId, current.Product?.Handle, plan.Handle);
                return ToInfo(await SettleAsync(subscription, call));
            }
            catch (MaxioCallFailure failure) when (failure.OutcomeUnknown)
            {
                var after = await TryReconcileAsync("MigrateSubscriptionProduct", async reconcile => (MaxioSubscription?)await ReadSubscriptionAsync(subscriptionId, reconcile));
                if (after is not null && IsLive(after) && string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("MigrateSubscriptionProduct outcome settled by read: subscription {SubscriptionId} is on {PlanHandle}.", subscriptionId, plan.Handle);
                    return ToInfo(after);
                }
                throw Translate(failure, "switch plans");
            }
        }, call.ReadToken);
    }

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionInfo> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken) =>
        GuardAsync(() => CancelCoreAsync(customer, subscriptionId, cancellationToken));

    private async Task<SubscriptionInfo> CancelCoreAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken)
    {
        using var call = new CallScope(cancellationToken, RequestBudget);
        var reference = CustomerReferenceFor(customer);
        await RequireOwnedSubscriptionAsync(reference, subscriptionId, call);

        return await _turns.TakeAsync(reference, async () =>
        {
            var current = await ReadSubscriptionAsync(subscriptionId, call);
            if (current.State == SubscriptionState.Canceled)
                return ToInfo(current); // repeat: already canceled

            try
            {
                var canceled = await WriteAsync("CancelSubscription", call, async token =>
                {
                    try
                    {
                        // No body: cancel immediately (scheduling options are a site feature and would defer it).
                        return await _client.SubscriptionStatus.CancelSubscription(
                            new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                            requestOptions: WriteOnce,
                            cancellationToken: token);
                    }
                    catch (ApiException<CancelSubscriptionError> ex)
                    {
                        throw MaxioCallFailure.Answered(ex.StatusCode, ex.Error.Match(
                            onCancelSubscriptionErrorResponse: body => MessagesFrom(body),
                            onNoContent: raw => MessagesFrom(raw),
                            otherwise: raw => MessagesFrom(raw)), ex);
                    }
                });

                var subscription = canceled.Subscription;
                if (subscription?.Id is null)
                    throw MaxioCallFailure.UnreadableSuccess("CancelSubscription returned no subscription.");
                _logger.LogInformation("Canceled Maxio subscription {SubscriptionId}; state {State}.", subscriptionId, subscription.State?.Value);
                return ToInfo(subscription);
            }
            catch (MaxioCallFailure failure) when (failure.OutcomeUnknown || failure.SaysAlreadyCanceled)
            {
                var after = await TryReconcileAsync("CancelSubscription", async reconcile => (MaxioSubscription?)await ReadSubscriptionAsync(subscriptionId, reconcile));
                if (after is not null && after.State == SubscriptionState.Canceled)
                {
                    _logger.LogWarning("CancelSubscription outcome settled by read: subscription {SubscriptionId} is canceled.", subscriptionId);
                    return ToInfo(after);
                }
                throw Translate(failure, "cancel the subscription");
            }
        }, call.ReadToken);
    }

    // ---------------------------------------------------------------- shared reads

    /// <summary>
    /// Cross-operation invariant: a subscription id a caller sends must be in the caller's own subscription list.
    /// Anything else — including another shopper's subscription — is reported as not found.
    /// </summary>
    private async Task RequireOwnedSubscriptionAsync(string reference, int subscriptionId, CallScope call)
    {
        var maxioCustomer = await FindCustomerAsync(reference, call);
        if (maxioCustomer is not null)
        {
            var subscriptions = await ListSubscriptionsAsync(maxioCustomer.Id!.Value, call);
            if (subscriptions.Any(r => r.Subscription?.Id == subscriptionId))
                return;
        }
        throw new SubscriptionBillingException(BillingFailureKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<MaxioSubscription> ReadSubscriptionAsync(int subscriptionId, CallScope call)
    {
        try
        {
            var response = await ReadAsync("ReadSubscription", call, token =>
                _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token));
            return response.Subscription?.Id is not null
                ? response.Subscription
                : throw MaxioCallFailure.UnreadableSuccess("ReadSubscription returned no subscription.");
        }
        catch (MaxioCallFailure failure) when (failure.Status == HttpStatusCode.NotFound)
        {
            throw new SubscriptionBillingException(BillingFailureKind.NotFound, $"Subscription {subscriptionId} was not found.");
        }
    }

    /// <summary>
    /// While a subscription is in a transient state (pending/assessing), re-reads it until it settles or the settle
    /// window ends. Best effort: the state is always reported as Maxio last gave it, and a failed re-read keeps the last value.
    /// </summary>
    private async Task<MaxioSubscription> SettleAsync(MaxioSubscription subscription, CallScope call)
    {
        var deadline = DateTimeOffset.UtcNow + SettleWindow;
        while (IsTransient(subscription) && DateTimeOffset.UtcNow + SettlePollInterval < deadline)
        {
            try
            {
                await Task.Delay(SettlePollInterval, call.ReadToken);
                subscription = await ReadSubscriptionAsync(subscription.Id!.Value, call);
            }
            catch (Exception ex) when (ex is MaxioCallFailure or SubscriptionBillingException or OperationCanceledException)
            {
                _logger.LogInformation("Stopped waiting for subscription {SubscriptionId} to settle; reporting state {State}.",
                    subscription.Id, subscription.State?.Value);
                break;
            }
        }
        return subscription;
    }

    private static bool IsTransient(MaxioSubscription subscription) =>
        subscription.State == SubscriptionState.Pending || subscription.State == SubscriptionState.Assessing;

    // ---------------------------------------------------------------- mapping

    private static bool IsLive(MaxioSubscription subscription) =>
        subscription.State is not null && !EndOfLifeStates.Contains(subscription.State);

    internal static SubscriptionInfo ToInfo(MaxioSubscription s)
    {
        var live = IsLive(s);
        return new SubscriptionInfo(
            Id: s.Id!.Value,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            Price: s.ProductPriceInCents is long cents ? cents / 100m : null,
            Currency: s.Currency,
            State: s.State?.Value ?? "unknown",
            IsActive: s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            NextBillingAt: live ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CanceledAt: s.CanceledAt);
    }

    private static string FirstNameFor(BillingCustomer customer)
    {
        var at = customer.Email.IndexOf('@');
        var local = at > 0 ? customer.Email[..at] : customer.UserName;
        return string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
    }

    private static IReadOnlyList<string> MessagesFrom(MaxioAdvancedBilling.Models.CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
            return Array.Empty<string>();
        if (body.Errors.TryGetListOfString(out var list))
            return list;
        if (body.Errors.TryGetCustomerError(out var error) && error.Customer is not null)
            return new[] { error.Customer };
        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> MessagesFrom(MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse body)
    {
        if (body.TryGetErrorListResponseModel(out var list))
            return list.Errors;
        if (body.TryGetSingleErrorResponseModel(out var single))
            return new[] { single.Error };
        return Array.Empty<string>();
    }

    /// <summary>Pulls Maxio's error strings out of an untyped error body; anything that is not that JSON shape yields nothing.</summary>
    private static IReadOnlyList<string> MessagesFrom(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Array.Empty<string>();
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                return errors.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            if (root.TryGetProperty("errors", out var single) && single.ValueKind == JsonValueKind.String)
                return new[] { single.GetString()! };
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return new[] { error.GetString()! };
        }
        catch (JsonException)
        {
            // not JSON (e.g. a gateway HTML page) — nothing caller-safe to extract
        }
        return Array.Empty<string>();
    }

    // ---------------------------------------------------------------- the one error boundary

    /// <summary>A read: keeps the SDK's retries, bounded by the request budget and the caller's abort.</summary>
    private Task<T> ReadAsync<T>(string operation, CallScope call, Func<CancellationToken, Task<T>> send) =>
        InvokeAsync(operation, call.ReadToken, call.CallerToken, isWrite: false, send);

    /// <summary>A write: sent once, bounded by the request budget only — a shopper hanging up never cuts it mid-flight.</summary>
    private Task<T> WriteAsync<T>(string operation, CallScope call, Func<CancellationToken, Task<T>> send) =>
        InvokeAsync(operation, call.WriteToken, CancellationToken.None, isWrite: true, send);

    private async Task<T> InvokeAsync<T>(string operation, CancellationToken token, CancellationToken callerToken, bool isWrite,
        Func<CancellationToken, Task<T>> send)
    {
        try
        {
            return await send(token);
        }
        catch (MaxioCallFailure failure)
        {
            if (failure.Status is not null)
                _logger.LogWarning("Maxio {Operation} answered {Status}: {Errors}", operation, (int)failure.Status, string.Join("; ", failure.Errors));
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            var errors = MessagesFrom(ex.Error);
            // A 404 on a lookup is an expected answer ("no such record"), not a fault.
            _logger.Log(ex.StatusCode == HttpStatusCode.NotFound ? LogLevel.Information : LogLevel.Warning,
                "Maxio {Operation} answered {Status}: {Errors}", operation, (int)ex.StatusCode, string.Join("; ", errors));
            throw MaxioCallFailure.Answered(ex.StatusCode, errors, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} answered {Status} with a body that could not be read as {TargetType}.",
                operation, (int)ex.StatusCode, ex.TargetType?.Name);
            throw (int)ex.StatusCode is >= 200 and < 300
                ? MaxioCallFailure.UnreadableSuccess($"{operation} returned an unreadable body.", ex)
                : MaxioCallFailure.Answered(ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} did not answer within {Timeout}{WriteNote}.", operation, ex.Timeout,
                isWrite ? "; the write's outcome is unknown" : "");
            throw MaxioCallFailure.NoAnswer($"{operation} timed out.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed without a usable response{WriteNote}.", operation,
                isWrite ? "; the write's outcome is unknown" : "");
            throw MaxioCallFailure.NoAnswer($"{operation} could not reach Maxio.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogCritical(ex, "Maxio {Operation} could not authenticate: credentials are not configured.", operation);
            throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            // Our own request budget ran out (the caller did not abort).
            _logger.LogError(ex, "Maxio {Operation} exceeded the request budget{WriteNote}.", operation,
                isWrite ? "; the write's outcome is unknown" : "");
            throw MaxioCallFailure.NoAnswer($"{operation} exceeded the request budget.", ex);
        }
    }

    /// <summary>
    /// The public boundary: whatever Maxio failure is still unhandled here came from a read (writes settle their own
    /// failures), so "no answer" means the provider is unavailable — not an unknown write outcome.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (MaxioCallFailure failure)
        {
            throw failure.Status is null
                ? new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: failure)
                : TranslateAnswered(failure);
        }
    }

    /// <summary>
    /// Runs the read that shows whether an ambiguous write took effect, on a fresh budget that neither the caller's
    /// abort nor the spent request budget can cut. A read that itself fails proves nothing and yields null.
    /// Member referenced by the plan's REPEATS rows.
    /// </summary>
    private async Task<T?> TryReconcileAsync<T>(string operation, Func<CallScope, Task<T?>> read) where T : class
    {
        using var reconcile = new CallScope(CancellationToken.None, ReconcileBudget);
        try
        {
            return await read(reconcile);
        }
        catch (Exception ex) when (ex is MaxioCallFailure or SubscriptionBillingException)
        {
            _logger.LogError(ex, "Reconciliation read after an ambiguous {Operation} failed.", operation);
            return null;
        }
    }

    /// <summary>Converts a Maxio call failure into the caller-facing billing failure. One mapping, used everywhere.</summary>
    private SubscriptionBillingException Translate(MaxioCallFailure failure, string action)
    {
        if (failure.OutcomeUnknown)
        {
            _logger.LogError("Could not confirm whether Maxio completed the request to {Action}.", action);
            return new SubscriptionBillingException(BillingFailureKind.OutcomeUnknown,
                $"We could not confirm whether the request to {action} completed. Please check your subscriptions before trying again.",
                innerException: failure);
        }
        return TranslateAnswered(failure);
    }

    private static SubscriptionBillingException TranslateAnswered(MaxioCallFailure failure) =>
        (int?)failure.Status switch
        {
            // Our credentials, our quota or our configuration — nothing the shopper can fix.
            401 or 403 or 429 => new(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: failure),
            404 => new(BillingFailureKind.NotFound, "The requested billing record was not found.", innerException: failure),
            400 or 409 or 422 => new(BillingFailureKind.Rejected, "The billing system rejected the request.", failure.Errors, failure),
            null => new(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: failure),
            _ => new(BillingFailureKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: failure),
        };

    /// <summary>
    /// Internal failure carried from a Maxio call to the decision about it. Never leaves this class:
    /// public members raise <see cref="SubscriptionBillingException"/> only.
    /// </summary>
    private sealed class MaxioCallFailure : Exception
    {
        private MaxioCallFailure(string message, HttpStatusCode? status, IReadOnlyList<string> errors, bool outcomeUnknown, Exception? inner)
            : base(message, inner)
        {
            Status = status;
            Errors = errors;
            OutcomeUnknown = outcomeUnknown;
        }

        /// <summary>The HTTP status Maxio answered with; null when nothing usable came back.</summary>
        public HttpStatusCode? Status { get; }
        public IReadOnlyList<string> Errors { get; }

        /// <summary>True when the provider may have acted but we could not tell (timeout, dropped connection, unreadable 2xx).</summary>
        public bool OutcomeUnknown { get; }

        public bool SaysAlreadyExistsOrInProgress =>
            Status == HttpStatusCode.UnprocessableEntity && Errors.Any(e =>
                e.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                || e.Contains("in progress", StringComparison.OrdinalIgnoreCase));

        public bool SaysAlreadyCanceled =>
            Status == HttpStatusCode.UnprocessableEntity && Errors.Any(e =>
                e.Contains("already", StringComparison.OrdinalIgnoreCase) && e.Contains("cancel", StringComparison.OrdinalIgnoreCase));

        public static MaxioCallFailure Answered(HttpStatusCode status, IReadOnlyList<string> errors, Exception inner) =>
            new($"Maxio answered {(int)status}.", status, errors, outcomeUnknown: false, inner);

        public static MaxioCallFailure NoAnswer(string message, Exception inner) =>
            new(message, null, Array.Empty<string>(), outcomeUnknown: true, inner);

        public static MaxioCallFailure UnreadableSuccess(string message, Exception? inner = null) =>
            new(message, null, Array.Empty<string>(), outcomeUnknown: true, inner);
    }

    /// <summary>
    /// The time budget for one shopper request. Reads are bound to the budget AND the caller's abort; writes to the
    /// budget only, so a disconnecting caller never cuts a write after Maxio may have acted.
    /// </summary>
    private sealed class CallScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;

        public CallScope(CancellationToken callerToken, TimeSpan budget)
        {
            CallerToken = callerToken;
            _budget = new CancellationTokenSource(budget);
            _read = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _budget.Token);
        }

        public CancellationToken CallerToken { get; }
        public CancellationToken ReadToken => _read.Token;
        public CancellationToken WriteToken => _budget.Token;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }
}
