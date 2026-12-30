using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing (the system of record).
/// <para>
/// Every write is sent exactly once (SDK retries off) and every write is a "repeat" operation: the read that proves
/// the desired state runs first (a match is the answer, nothing is sent), and after an ambiguous failure (timeout,
/// dropped connection, unreadable 2xx) or a refusal, the same read runs once more to settle the outcome.
/// Concurrent copies of the same request take turns on <see cref="KeyedTurns"/>.
/// </para>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Passed to every non-GET call so the SDK never resends a write on its own.</summary>
    internal static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    /// <summary>Total budget for all Maxio calls made while serving one inbound request.</summary>
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    /// <summary>Fresh budget for the single settling read after an ambiguous write (the main budget may be spent).</summary>
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    internal const int PlanPageSize = 200;
    internal const int MaxPlanPages = 10;

    private static readonly SubscriptionState[] LiveStates =
    [
        SubscriptionState.Active,
        SubscriptionState.Assessing,
        SubscriptionState.Pending,
        SubscriptionState.Trialing,
        SubscriptionState.Paused,
    ];

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    /// <summary>Site architecture → collection method; read once per process after the first successful read.</summary>
    private volatile CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _turns = turns;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Public operations
    // ------------------------------------------------------------------------------------------------------------

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var scope = new CallScope(cancellationToken);
        return await LoadPlansAsync(scope).ConfigureAwait(false);
    }

    public async Task<SubscriptionOutcome> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        if (string.IsNullOrWhiteSpace(subscriber.Reference))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "The caller has no usable identity.");
        }
        planHandle = RequirePlanHandle(planHandle);

        using var scope = new CallScope(cancellationToken);
        await RequireOfferedPlanAsync(planHandle, scope).ConfigureAwait(false);

        return await _turns.TakeAsync($"subscriber:{subscriber.Reference}", async () =>
        {
            var collectionMethod = await GetCollectionMethodAsync(scope).ConfigureAwait(false);
            var customerId = await EnsureCustomerAsync(subscriber, scope).ConfigureAwait(false);

            // Read first: a live subscription to the requested plan is the answer to a repeated request.
            var existing = FindLiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, scope.ReadToken, scope.CallerToken).ConfigureAwait(false), planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: customer {CustomerId} already holds live subscription {SubscriptionId} on plan {PlanHandle}.",
                    customerId, existing.Id, planHandle);
                return new SubscriptionOutcome(ToDetails(existing), AlreadyInRequestedState: true);
            }

            SubscriptionResponse response;
            try
            {
                response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No payment method is captured by this integration, so the shopper is invoiced
                                // instead of auto-charged (automatic collection is refused without a card on file).
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken).ConfigureAwait(false);
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var reasons = ex.Error.Match(
                    onErrorListResponseModel: body => JoinErrors(body.Errors),
                    otherwise: _ => null);
                _logger.LogWarning("CreateSubscription refused (422) for customer {CustomerId}, plan {PlanHandle}: {Reasons}", customerId, planHandle, reasons);
                // A refusal can mean a concurrent copy got there first: settle with the read.
                var settled = await ReconcileSubscribeAsync(customerId, planHandle, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: true);
                }
                throw new BillingException(BillingErrorKind.Rejected, reasons ?? "The billing provider refused to create the subscription.", ex);
            }
            catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
            {
                _logger.LogError(ex, "CreateSubscription outcome unknown for customer {CustomerId}, plan {PlanHandle}; reconciling.", customerId, planHandle);
                var settled = await ReconcileSubscribeAsync(customerId, planHandle, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                throw OutcomeUnknown("subscription", ex);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw FromProviderStatus("CreateSubscription", ex, ex.Error.Match(
                    onErrorListResponseModel: body => JoinErrors(body.Errors),
                    otherwise: _ => null));
            }
            catch (Exception ex) when (IsSdkFailure(ex))
            {
                throw FromSdkFailure("CreateSubscription", ex);
            }

            var created = response.Subscription;
            if (created?.Id is null || !IsLiveOnPlan(created, planHandle))
            {
                // A 2xx without a readable subscription on the requested plan proves nothing: settle with the read.
                _logger.LogWarning("CreateSubscription returned no usable subscription for customer {CustomerId}; reconciling.", customerId);
                var settled = await ReconcileSubscribeAsync(customerId, planHandle, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                if (created?.Id is not null)
                {
                    // Created, but not in a live state on the plan (e.g. a payment problem): report what Maxio holds.
                    _logger.LogWarning("Subscription {SubscriptionId} was created in state {State}.", created.Id, created.State?.Value);
                    return new SubscriptionOutcome(ToDetails(created), AlreadyInRequestedState: false);
                }
                throw OutcomeUnknown("subscription", null);
            }

            _logger.LogInformation("Created subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle} ({State}).",
                created.Id, customerId, planHandle, created.State?.Value);
            return new SubscriptionOutcome(ToDetails(created), AlreadyInRequestedState: false);
        }, scope.ReadToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string subscriberReference, CancellationToken cancellationToken)
    {
        using var scope = new CallScope(cancellationToken);
        var customer = await FindCustomerAsync(subscriberReference, scope.ReadToken, scope.CallerToken).ConfigureAwait(false);
        if (customer?.Id is not int customerId)
        {
            return [];
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, scope.ReadToken, scope.CallerToken).ConfigureAwait(false);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(ToDetails)
            .ToList();
    }

    public async Task<SubscriptionOutcome> SwitchPlanAsync(string subscriberReference, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        planHandle = RequirePlanHandle(planHandle);
        using var scope = new CallScope(cancellationToken);
        await RequireOfferedPlanAsync(planHandle, scope).ConfigureAwait(false);

        return await _turns.TakeAsync($"subscription:{subscriptionId}", async () =>
        {
            var current = await FindOwnedSubscriptionAsync(subscriberReference, subscriptionId, scope.ReadToken, scope.CallerToken).ConfigureAwait(false);

            if (IsLiveOnPlan(current, planHandle))
            {
                _logger.LogInformation("Switch repeat: subscription {SubscriptionId} is already on plan {PlanHandle}.", subscriptionId, planHandle);
                return new SubscriptionOutcome(ToDetails(current), AlreadyInRequestedState: true);
            }
            if (!IsLive(current))
            {
                throw new BillingException(BillingErrorKind.Conflict,
                    $"Subscription {subscriptionId} is '{StateOf(current)}'; only an active subscription can switch plans.");
            }

            SubscriptionResponse response;
            try
            {
                response = await _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription
                            {
                                // Immediate product change; ProductChangeDelayed stays null (true would defer to renewal).
                                ProductHandle = planHandle,
                                // Its initializer default would otherwise be serialized; this change is about the product only.
                                DeferSignup = null,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken).ConfigureAwait(false);
            }
            catch (ApiException<UpdateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var reasons = ex.Error.Match(
                    onErrorListResponseModel: body => JoinErrors(body.Errors),
                    otherwise: _ => null);
                _logger.LogWarning("UpdateSubscription (switch) refused (422) for subscription {SubscriptionId}: {Reasons}", subscriptionId, reasons);
                var settled = await ReconcileByReadAsync(subscriptionId, s => IsLiveOnPlan(s, planHandle), cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: true);
                }
                throw new BillingException(BillingErrorKind.Rejected, reasons ?? "The billing provider refused the plan change.", ex);
            }
            catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
            {
                _logger.LogError(ex, "UpdateSubscription (switch) outcome unknown for subscription {SubscriptionId}; reconciling.", subscriptionId);
                var settled = await ReconcileByReadAsync(subscriptionId, s => IsLiveOnPlan(s, planHandle), cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                throw OutcomeUnknown("plan change", ex);
            }
            catch (ApiException<UpdateSubscriptionError> ex)
            {
                throw FromProviderStatus("UpdateSubscription", ex, ex.Error.Match(
                    onErrorListResponseModel: body => JoinErrors(body.Errors),
                    otherwise: _ => null));
            }
            catch (Exception ex) when (IsSdkFailure(ex))
            {
                throw FromSdkFailure("UpdateSubscription", ex);
            }

            var updated = response.Subscription;
            if (updated is null || !IsLiveOnPlan(updated, planHandle))
            {
                var settled = await ReconcileByReadAsync(subscriptionId, s => IsLiveOnPlan(s, planHandle), cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                _logger.LogError("UpdateSubscription returned 2xx but subscription {SubscriptionId} is not on plan {PlanHandle}.", subscriptionId, planHandle);
                throw new BillingException(BillingErrorKind.OutcomeUnknown,
                    "The billing provider accepted the plan change but did not confirm it. Check GET /api/my-subscriptions before retrying.");
            }

            _logger.LogInformation("Switched subscription {SubscriptionId} to plan {PlanHandle}.", subscriptionId, planHandle);
            return new SubscriptionOutcome(ToDetails(updated), AlreadyInRequestedState: false);
        }, scope.ReadToken).ConfigureAwait(false);
    }

    public async Task<SubscriptionOutcome> CancelAsync(string subscriberReference, int subscriptionId, CancellationToken cancellationToken)
    {
        using var scope = new CallScope(cancellationToken);

        return await _turns.TakeAsync($"subscription:{subscriptionId}", async () =>
        {
            var current = await FindOwnedSubscriptionAsync(subscriberReference, subscriptionId, scope.ReadToken, scope.CallerToken).ConfigureAwait(false);

            if (IsCanceled(current))
            {
                _logger.LogInformation("Cancel repeat: subscription {SubscriptionId} is already canceled.", subscriptionId);
                return new SubscriptionOutcome(ToDetails(current), AlreadyInRequestedState: true);
            }

            SubscriptionResponse response;
            try
            {
                // No body: omitting every schedule option cancels immediately.
                response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: SendOnce,
                    cancellationToken: scope.WriteToken).ConfigureAwait(false);
            }
            catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var reasons = ex.Error.Match(
                    onNoContent: _ => null,
                    onCancelSubscriptionErrorResponse: body => body.Match(
                        onErrorListResponseModel: list => JoinErrors(list.Errors),
                        onSingleErrorResponseModel: single => single.Error,
                        otherwise: _ => null),
                    otherwise: _ => null);
                _logger.LogWarning("CancelSubscription refused (422) for subscription {SubscriptionId}: {Reasons}", subscriptionId, reasons);
                // "Already canceled" is a refusal whose answer is the record itself: settle with the read.
                var settled = await ReconcileByReadAsync(subscriptionId, IsCanceled, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: true);
                }
                throw new BillingException(BillingErrorKind.Rejected, reasons ?? "The billing provider refused the cancellation.", ex);
            }
            catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
            {
                _logger.LogError(ex, "CancelSubscription outcome unknown for subscription {SubscriptionId}; reconciling.", subscriptionId);
                var settled = await ReconcileByReadAsync(subscriptionId, IsCanceled, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                throw OutcomeUnknown("cancellation", ex);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                throw FromProviderStatus("CancelSubscription", ex, ex.Error.Match(
                    onNoContent: _ => null,
                    onCancelSubscriptionErrorResponse: body => body.Match(
                        onErrorListResponseModel: list => JoinErrors(list.Errors),
                        onSingleErrorResponseModel: single => single.Error,
                        otherwise: _ => null),
                    otherwise: _ => null));
            }
            catch (Exception ex) when (IsSdkFailure(ex))
            {
                throw FromSdkFailure("CancelSubscription", ex);
            }

            var canceled = response.Subscription;
            if (canceled is null || !IsCanceled(canceled))
            {
                var settled = await ReconcileByReadAsync(subscriptionId, IsCanceled, cancellationToken).ConfigureAwait(false);
                if (settled is not null)
                {
                    return new SubscriptionOutcome(ToDetails(settled), AlreadyInRequestedState: false);
                }
                _logger.LogError("CancelSubscription returned 2xx but subscription {SubscriptionId} is not canceled.", subscriptionId);
                throw new BillingException(BillingErrorKind.OutcomeUnknown,
                    "The billing provider accepted the cancellation but did not confirm it. Check GET /api/my-subscriptions before retrying.");
            }

            _logger.LogInformation("Canceled subscription {SubscriptionId}.", subscriptionId);
            return new SubscriptionOutcome(ToDetails(canceled), AlreadyInRequestedState: false);
        }, scope.ReadToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Plans
    // ------------------------------------------------------------------------------------------------------------

    private async Task<PlanCatalog> LoadPlansAsync(CallScope scope)
    {
        var familyId = "handle:" + _settings.Value.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> products;
            try
            {
                products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: scope.ReadToken).ConfigureAwait(false);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Our configuration names a family the site does not have: a deployment fault, not the caller's.
                _logger.LogError("Configured Maxio product family (Maxio:ProductFamilyHandle) was not found on the site.");
                throw new BillingException(BillingErrorKind.ProviderUnavailable, "The subscription plan catalog is not available.", ex);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw FromProviderStatus("ListProductsForProductFamily", ex, ex.Error.Match<string?>(
                    onString: text => text,
                    otherwise: _ => null));
            }
            catch (Exception ex) when (IsSdkFailure(ex) || IsBudgetExpiry(ex, scope.CallerToken))
            {
                throw FromSdkFailure("ListProductsForProductFamily", ex);
            }

            foreach (var item in products)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    (product.PriceInCents ?? 0) / 100m,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < PlanPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Plan listing stopped at the cap of {MaxPages} pages; the catalog returned is partial.", MaxPlanPages);
        }

        return new PlanCatalog(plans, complete);
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CallScope scope)
    {
        var catalog = await LoadPlansAsync(scope).ConfigureAwait(false);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }

        if (!catalog.IsComplete)
        {
            // We could not see the whole catalog, so absence is unproven.
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The subscription plan catalog could not be read completely; try again later.");
        }

        throw new BillingException(BillingErrorKind.InvalidRequest,
            $"'{planHandle}' is not an available subscription plan. See GET /api/subscription-plans.");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Site
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The non-automatic payment collection method the site's architecture accepts: <c>remittance</c> on Relationship
    /// Invoicing sites (the current architecture, also assumed when the flag is absent), <c>invoice</c> on legacy
    /// statement-based sites.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CallScope scope)
    {
        if (_collectionMethod is { } cached)
        {
            return cached;
        }

        SiteResponse site;
        try
        {
            site = await _client.Sites.ReadSite(cancellationToken: scope.ReadToken).ConfigureAwait(false);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderStatus("ReadSite", ex, null);
        }
        catch (Exception ex) when (IsSdkFailure(ex) || IsBudgetExpiry(ex, scope.CallerToken))
        {
            throw FromSdkFailure("ReadSite", ex);
        }

        var method = site.Site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _collectionMethod = method;
        _logger.LogInformation("Maxio site uses {Architecture}; new subscriptions use '{CollectionMethod}' collection.",
            method == CollectionMethod.Invoice ? "statement-based invoicing" : "relationship invoicing", method.Value);
        return method;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Customers
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Returns the Maxio customer id for the subscriber, creating the customer only when none exists.</summary>
    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CallScope scope)
    {
        var existing = await FindCustomerAsync(subscriber.Reference, scope.ReadToken, scope.CallerToken).ConfigureAwait(false);
        if (existing?.Id is int existingId)
        {
            return existingId;
        }

        CustomerResponse response;
        try
        {
            response = await _client.Customers.CreateCustomer(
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
                requestOptions: SendOnce,
                cancellationToken: scope.WriteToken).ConfigureAwait(false);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var reasons = ex.Error.Match(
                onCustomerErrorResponseModel: body => body.Errors?.Match(
                    onCustomerError: error => error.Customer,
                    onListOfString: list => JoinErrors(list),
                    otherwise: _ => null),
                otherwise: _ => null);
            _logger.LogWarning("CreateCustomer refused (422): {Reasons}", reasons);
            // A duplicate reference means the customer exists (e.g. created by a concurrent request): settle with the read.
            var settled = await ReconcileCustomerAsync(subscriber.Reference, scope.CallerToken).ConfigureAwait(false);
            if (settled is int settledId)
            {
                return settledId;
            }
            throw new BillingException(BillingErrorKind.Rejected, reasons ?? "The billing provider refused to create the customer account.", ex);
        }
        catch (Exception ex) when (IsAmbiguousWriteFailure(ex))
        {
            _logger.LogError(ex, "CreateCustomer outcome unknown; reconciling by reference.");
            var settled = await ReconcileCustomerAsync(subscriber.Reference, scope.CallerToken).ConfigureAwait(false);
            if (settled is int settledId)
            {
                return settledId;
            }
            throw OutcomeUnknown("customer account", ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw FromProviderStatus("CreateCustomer", ex, null);
        }
        catch (Exception ex) when (IsSdkFailure(ex))
        {
            throw FromSdkFailure("CreateCustomer", ex);
        }

        if (response.Customer.Id is int createdId)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId}.", createdId);
            return createdId;
        }

        var reconciled = await ReconcileCustomerAsync(subscriber.Reference, scope.CallerToken).ConfigureAwait(false);
        return reconciled ?? throw OutcomeUnknown("customer account", null);
    }

    /// <summary>Looks a customer up by reference; <c>null</c> when Maxio has none.</summary>
    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token, CancellationToken callerToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token).ConfigureAwait(false);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderStatus("ReadCustomerByReference", ex, null);
        }
        catch (Exception ex) when (IsSdkFailure(ex) || IsBudgetExpiry(ex, callerToken))
        {
            throw FromSdkFailure("ReadCustomerByReference", ex);
        }
    }

    private async Task<int?> ReconcileCustomerAsync(string reference, CancellationToken callerToken)
    {
        using var reconcile = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        reconcile.CancelAfter(ReconcileBudget);
        try
        {
            var customer = await FindCustomerAsync(reference, reconcile.Token, callerToken).ConfigureAwait(false);
            return customer?.Id;
        }
        catch (BillingException ex)
        {
            _logger.LogError(ex, "Reconciling read for a customer failed.");
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Subscriptions
    // ------------------------------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken token, CancellationToken callerToken)
    {
        IReadOnlyList<SubscriptionResponse> responses;
        try
        {
            responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token).ConfigureAwait(false);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderStatus("ListCustomerSubscriptions", ex, null);
        }
        catch (Exception ex) when (IsSdkFailure(ex) || IsBudgetExpiry(ex, callerToken))
        {
            throw FromSdkFailure("ListCustomerSubscriptions", ex);
        }

        return responses
            .Select(r => r?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    /// <summary>The caller's own subscription with this id; <see cref="BillingErrorKind.NotFound"/> otherwise.</summary>
    private async Task<Subscription> FindOwnedSubscriptionAsync(string subscriberReference, int subscriptionId, CancellationToken token, CancellationToken callerToken)
    {
        var customer = await FindCustomerAsync(subscriberReference, token, callerToken).ConfigureAwait(false);
        if (customer?.Id is int customerId)
        {
            var owned = (await ListCustomerSubscriptionsAsync(customerId, token, callerToken).ConfigureAwait(false))
                .FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
            {
                return owned;
            }
        }

        throw new BillingException(BillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found for the current user.");
    }

    private async Task<Subscription?> ReconcileSubscribeAsync(int customerId, string planHandle, CancellationToken callerToken)
    {
        using var reconcile = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        reconcile.CancelAfter(ReconcileBudget);
        try
        {
            return FindLiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, reconcile.Token, callerToken).ConfigureAwait(false), planHandle);
        }
        catch (BillingException ex)
        {
            _logger.LogError(ex, "Reconciling read for customer {CustomerId} failed.", customerId);
            return null;
        }
    }

    private async Task<Subscription?> ReconcileByReadAsync(int subscriptionId, Func<Subscription, bool> isDone, CancellationToken callerToken)
    {
        using var reconcile = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        reconcile.CancelAfter(ReconcileBudget);
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: reconcile.Token).ConfigureAwait(false);
            var subscription = response.Subscription;
            return subscription is not null && isDone(subscription) ? subscription : null;
        }
        catch (Exception ex) when (IsSdkFailure(ex) || (ex is OperationCanceledException && !callerToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Reconciling read for subscription {SubscriptionId} failed.", subscriptionId);
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Mapping helpers
    // ------------------------------------------------------------------------------------------------------------

    private static string RequirePlanHandle(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.");
        }
        return planHandle.Trim();
    }

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => IsLiveOnPlan(s, planHandle))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

    private static bool IsLive(Subscription subscription) =>
        subscription.State is not null && LiveStates.Contains(subscription.State);

    private static bool IsLiveOnPlan(Subscription subscription, string planHandle) =>
        IsLive(subscription) && string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal);

    private static bool IsCanceled(Subscription subscription) =>
        subscription.State is not null && subscription.State == SubscriptionState.Canceled;

    private static string StateOf(Subscription subscription) => subscription.State?.Value ?? "unknown";

    internal static SubscriptionDetails ToDetails(Subscription subscription)
    {
        var live = IsLive(subscription);
        return new SubscriptionDetails(
            subscription.Id ?? 0,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            (subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents) is long cents ? cents / 100m : null,
            StateOf(subscription),
            live,
            live ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            subscription.ActivatedAt,
            subscription.CanceledAt,
            subscription.CreatedAt);
    }

    private static string? JoinErrors(IReadOnlyList<string>? errors) =>
        errors is null || errors.Count == 0 ? null : string.Join(" ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));

    // ------------------------------------------------------------------------------------------------------------
    // Error translation — one ladder for every call
    // ------------------------------------------------------------------------------------------------------------

    private static bool IsSdkFailure(Exception ex) => ex is SdkException;

    /// <summary>A write failure after which Maxio may or may not have acted.</summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300)
        || ex is OperationCanceledException; // writes run on the call budget only, never the caller's token

    /// <summary>A cancellation that came from our own budget, not from the caller (whose cancellation propagates).</summary>
    private static bool IsBudgetExpiry(Exception ex, CancellationToken callerToken) =>
        ex is OperationCanceledException && !callerToken.IsCancellationRequested;

    private BillingException FromProviderStatus(string operation, ApiException ex, string? providerMessage)
    {
        var status = (int)ex.StatusCode;
        switch (status)
        {
            case 401:
            case 403:
                _logger.LogError("Maxio rejected our credentials on {Operation} ({Status}). Check Maxio:ApiKey / Maxio:Subdomain.", operation, status);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unavailable.", ex);
            case 404:
                _logger.LogWarning("Maxio returned 404 on {Operation}.", operation);
                return new BillingException(BillingErrorKind.NotFound, providerMessage ?? "The requested billing record was not found.", ex);
            case 429:
                _logger.LogWarning("Maxio rate-limited {Operation}: {Body}", operation, providerMessage);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is busy; try again shortly.", ex);
            case 400:
            case 409:
            case 422:
                _logger.LogWarning("Maxio refused {Operation} ({Status}): {Reasons}", operation, status, providerMessage);
                return new BillingException(BillingErrorKind.Rejected, providerMessage ?? "The billing provider rejected the request.", ex);
            default:
                _logger.LogError("Maxio failed {Operation} with status {Status}.", operation, status);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException FromSdkFailure(string operation, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio returned an unreadable success body on {Operation}.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider returned a response that could not be processed.", ex);
            case ResponseDeserializationException rde:
                return FromProviderStatus(operation, rde, null);
            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogError(ex, "Maxio did not answer {Operation} in time.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable on {Operation}.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are not configured for {Operation}.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unavailable.", ex);
            case ApiException api:
                return FromProviderStatus(operation, api, null);
            default:
                _logger.LogError(ex, "Unexpected Maxio SDK failure on {Operation}.", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    private static BillingException OutcomeUnknown(string what, Exception? cause) =>
        new(BillingErrorKind.OutcomeUnknown,
            $"The billing provider did not confirm the {what} request, and its outcome could not be verified. " +
            "Check GET /api/my-subscriptions before retrying; retrying the same request is safe.",
            cause);

    /// <summary>
    /// The budget for one inbound request: reads are bounded by the budget and abort with the caller;
    /// writes are bounded by the budget only, so a caller hanging up never cuts a write after Maxio may have acted.
    /// </summary>
    private sealed class CallScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;

        public CallScope(CancellationToken callerToken)
        {
            CallerToken = callerToken;
            _budget = new CancellationTokenSource(CallBudget);
            _read = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, callerToken);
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
