using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CancelSubscriptionSdkRequest = MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts Maxio Advanced Billing for the shopper subscription flows. Maxio is the system of record: nothing
/// about customers or subscriptions is stored locally; the shopper's Maxio customer is found by
/// <c>reference</c> = their eShopOnWeb user name.
/// </summary>
/// <remarks>
/// Resilience rules applied to every flow:
/// <list type="bullet">
/// <item>Reads keep the SDK's retries; every write is sent exactly once (<see cref="_writeOnce"/>).</item>
/// <item>Each flow runs under one call budget (<see cref="CallBudget"/>). Reads also stop when the caller
/// disconnects; a write never does, because the provider may already have acted.</item>
/// <item>None of the writes has a real idempotency key, so each repeatable write reads first (a match is the
/// answer), and after a dropped connection / timeout reads once more to learn whether it took effect.</item>
/// <item>Concurrent copies of the same write take turns on <see cref="KeyedTurns"/>.</item>
/// </list>
/// </remarks>
public sealed class SubscriptionBillingService
{
    internal const int PlanPageSize = 200;   // the maximum per_page Maxio accepts for this list
    internal const int MaxPlanPages = 5;
    internal const int LargeSubscriptionListThreshold = 200;
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    private const string RequestIdHeader = "X-Request-Id";
    private const string CancellationMessage = "Canceled by the shopper from eShopOnWeb.";

    /// <summary>States in which a subscription is still held (live or in a payment-problem state).</summary>
    private static readonly SubscriptionState[] HeldStates =
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Assessing,
        SubscriptionState.Pending, SubscriptionState.Paused, SubscriptionState.PastDue,
        SubscriptionState.SoftFailure, SubscriptionState.Unpaid, SubscriptionState.AwaitingSignup,
    };

    /// <summary>States Maxio allows a product migration from.</summary>
    private static readonly SubscriptionState[] MigratableStates =
    {
        SubscriptionState.Active, SubscriptionState.Trialing,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioOptions> _options;
    private readonly KeyedTurns _turns;
    private readonly ILogger<SubscriptionBillingService> _logger;

    /// <summary>Per-call options for reads: client retries kept, response request-id observed.</summary>
    private readonly RequestOptions _readOptions;

    /// <summary>Per-call options shared by every write: retries off, so a write is never resent by the SDK.</summary>
    private readonly RequestOptions _writeOnce;

    /// <summary>
    /// The site's card-less collection method, read once from Maxio (it is site-wide configuration, one value
    /// per process — not per user). Guarded so concurrent first requests read it once.
    /// </summary>
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private CollectionMethod? _cardlessCollectionMethod;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        KeyedTurns turns, ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _options = options;
        _turns = turns;
        _logger = logger;

        var requestIdHook = SdkHook.OnResponse(LogProviderRequestId);
        _readOptions = new RequestOptions { Hooks = new[] { requestIdHook } };
        _writeOnce = new RequestOptions { MaxRetries = 0, Hooks = new[] { requestIdHook } };
    }

    // ------------------------------------------------------------------------------------------------
    // Public flows
    // ------------------------------------------------------------------------------------------------

    /// <summary>Lists the active plans in the configured product family.</summary>
    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var scope = new CallScope(requestAborted);
        return await Guard(() => LoadPlansAsync(scope));
    }

    /// <summary>Lists the caller's subscriptions. A caller with no Maxio customer has none (nothing is created).</summary>
    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken requestAborted)
    {
        using var scope = new CallScope(requestAborted);
        return await Guard(async () =>
        {
            var customer = await FindCustomerAsync(userName, scope.ReadToken, scope.CallerAborted);
            if (customer is null)
            {
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            }

            var subscriptions = await ListSubscriptionsAsync(customer.Id!.Value, scope.ReadToken, scope.CallerAborted);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToSubscriptionDto)
                .ToList();
        });
    }

    /// <summary>
    /// Subscribes the caller to <paramref name="planHandle"/>. Idempotent per (user, plan): when the caller
    /// already holds a subscription to that plan it is returned and nothing is created.
    /// </summary>
    public async Task<SubscribeOutcome> SubscribeAsync(string userName, string email, string planHandle,
        CancellationToken requestAborted)
    {
        using var scope = new CallScope(requestAborted);
        return await Guard(async () =>
        {
            var plan = await ResolvePlanAsync(planHandle, scope);

            return await _turns.TakeAsync("customer:" + userName, async () =>
            {
                var customer = await EnsureCustomerAsync(userName, email, scope);
                var customerId = customer.Id!.Value;

                var held = FindHeldSubscription(
                    await ListSubscriptionsAsync(customerId, scope.ReadToken, scope.CallerAborted), plan.Handle);
                if (held is not null)
                {
                    _logger.LogInformation(
                        "Subscribe repeat: Maxio customer {CustomerId} already holds subscription {SubscriptionId} on plan {PlanHandle}",
                        customerId, held.Id, plan.Handle);
                    return new SubscribeOutcome(ToSubscriptionDto(held), created: false);
                }

                var collectionMethod = await GetCardlessCollectionMethodAsync(scope);

                Subscription? created;
                try
                {
                    var response = await Invoke("CreateSubscription",
                        token => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // Shoppers subscribe without card capture: the plans need no payment
                                    // method, so the subscription is invoice-billed instead of charged.
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        }, _writeOnce, token),
                        scope.WriteToken, scope.CallerAborted);
                    created = response.Subscription;
                }
                catch (ApiException<CreateSubscriptionError> ex)
                {
                    throw ex.Error.Match(
                        onErrorListResponseModel: body => Refused("CreateSubscription", ex.StatusCode, body.Errors, ex),
                        otherwise: raw => FromProviderStatus("CreateSubscription", ex.StatusCode, ErrorsFrom(raw), ex));
                }
                catch (MaxioUnreachableException ex)
                {
                    created = await ReconcileAsync(ex, "CreateSubscription", async token =>
                        FindHeldSubscription(await ListSubscriptionsAsync(customerId, token, CancellationToken.None), plan.Handle));
                }

                if (created?.Id is null)
                {
                    // 2xx without a subscription body: settle what happened by reading, never assume.
                    created = await ReconcileAsync(null, "CreateSubscription", async token =>
                        FindHeldSubscription(await ListSubscriptionsAsync(customerId, token, CancellationToken.None), plan.Handle));
                }

                _logger.LogInformation(
                    "Subscribed: Maxio customer {CustomerId} subscription {SubscriptionId} on plan {PlanHandle}, state {State}",
                    customerId, created.Id, plan.Handle, created.State?.Value);
                return new SubscribeOutcome(ToSubscriptionDto(created), created: true);
            }, scope.ReadToken);
        });
    }

    /// <summary>
    /// Moves one of the caller's subscriptions to <paramref name="planHandle"/>. A subscription already on that
    /// plan is the answer (nothing is sent).
    /// </summary>
    public async Task<SubscriptionChangeOutcome> SwitchPlanAsync(string userName, int subscriptionId, string planHandle,
        CancellationToken requestAborted)
    {
        using var scope = new CallScope(requestAborted);
        return await Guard(async () =>
        {
            var plan = await ResolvePlanAsync(planHandle, scope);

            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await FindOwnedSubscriptionAsync(userName, subscriptionId, scope);

                if (IsOnPlan(current, plan.Handle))
                {
                    _logger.LogInformation("Switch repeat: subscription {SubscriptionId} is already on plan {PlanHandle}",
                        subscriptionId, plan.Handle);
                    return new SubscriptionChangeOutcome(ToSubscriptionDto(current), changed: false);
                }

                if (current.State is null || !MigratableStates.Contains(current.State))
                {
                    throw new BillingException(409,
                        $"Subscription {subscriptionId} is '{current.State?.Value ?? "unknown"}'; only active or trialing subscriptions can switch plans.");
                }

                Subscription? migrated;
                try
                {
                    var response = await Invoke("MigrateSubscriptionProduct",
                        token => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = plan.Handle,
                                    // Prorate against the current period rather than resetting it and charging
                                    // the full new price immediately (plans do not require a card on file).
                                    PreservePeriod = true,
                                },
                            },
                        }, _writeOnce, token),
                        scope.WriteToken, scope.CallerAborted);
                    migrated = response.Subscription;
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    throw ex.Error.Match(
                        onErrorListResponseModel: body => Refused("MigrateSubscriptionProduct", ex.StatusCode, body.Errors, ex),
                        otherwise: raw => FromProviderStatus("MigrateSubscriptionProduct", ex.StatusCode, ErrorsFrom(raw), ex));
                }
                catch (MaxioUnreachableException ex)
                {
                    migrated = await ReconcileAsync(ex, "MigrateSubscriptionProduct", async token =>
                    {
                        var read = await ReadSubscriptionAsync(subscriptionId, token, CancellationToken.None);
                        return IsOnPlan(read, plan.Handle) ? read : null;
                    });
                }

                if (migrated is null || !IsOnPlan(migrated, plan.Handle))
                {
                    migrated = await ReconcileAsync(null, "MigrateSubscriptionProduct", async token =>
                    {
                        var read = await ReadSubscriptionAsync(subscriptionId, token, CancellationToken.None);
                        return IsOnPlan(read, plan.Handle) ? read : null;
                    });
                }

                _logger.LogInformation("Switched: subscription {SubscriptionId} from plan {FromPlan} to plan {ToPlan}",
                    subscriptionId, current.Product?.Handle, plan.Handle);
                return new SubscriptionChangeOutcome(ToSubscriptionDto(migrated), changed: true);
            }, scope.ReadToken);
        });
    }

    /// <summary>
    /// Cancels one of the caller's subscriptions immediately. A subscription already canceled is the answer.
    /// </summary>
    public async Task<SubscriptionChangeOutcome> CancelAsync(string userName, int subscriptionId, CancellationToken requestAborted)
    {
        using var scope = new CallScope(requestAborted);
        return await Guard(async () =>
        {
            return await _turns.TakeAsync("subscription:" + subscriptionId, async () =>
            {
                var current = await FindOwnedSubscriptionAsync(userName, subscriptionId, scope);

                if (IsCanceled(current))
                {
                    _logger.LogInformation("Cancel repeat: subscription {SubscriptionId} is already canceled", subscriptionId);
                    return new SubscriptionChangeOutcome(ToSubscriptionDto(current), changed: false);
                }

                Subscription? canceled;
                try
                {
                    var response = await Invoke("CancelSubscription",
                        token => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionSdkRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest
                            {
                                Subscription = new CancellationOptions { CancellationMessage = CancellationMessage },
                            },
                        }, _writeOnce, token),
                        scope.WriteToken, scope.CallerAborted);
                    canceled = response.Subscription;
                }
                catch (ApiException<CancelSubscriptionError> ex)
                {
                    var failure = ex.Error.Match(
                        onCancelSubscriptionErrorResponse: body => Refused("CancelSubscription", ex.StatusCode, ErrorsFrom(body), ex),
                        onNoContent: _ => new BillingException(404, $"Subscription {subscriptionId} was not found.", innerException: ex),
                        otherwise: raw => FromProviderStatus("CancelSubscription", ex.StatusCode, ErrorsFrom(raw), ex));

                    if (failure.StatusCode != 422)
                    {
                        throw failure;
                    }

                    // A refusal may mean another request canceled it first: settle by reading, once.
                    var reread = await ReadSubscriptionOrNullAsync(subscriptionId);
                    if (reread is not null && IsCanceled(reread))
                    {
                        return new SubscriptionChangeOutcome(ToSubscriptionDto(reread), changed: false);
                    }

                    throw failure;
                }
                catch (MaxioUnreachableException ex)
                {
                    canceled = await ReconcileAsync(ex, "CancelSubscription", async token =>
                    {
                        var read = await ReadSubscriptionAsync(subscriptionId, token, CancellationToken.None);
                        return IsCanceled(read) ? read : null;
                    });
                }

                if (canceled is null || !IsCanceled(canceled))
                {
                    canceled = await ReconcileAsync(null, "CancelSubscription", async token =>
                    {
                        var read = await ReadSubscriptionAsync(subscriptionId, token, CancellationToken.None);
                        return IsCanceled(read) ? read : null;
                    });
                }

                _logger.LogInformation("Canceled: subscription {SubscriptionId} (plan {PlanHandle})",
                    subscriptionId, canceled.Product?.Handle);
                return new SubscriptionChangeOutcome(ToSubscriptionDto(canceled), changed: true);
            }, scope.ReadToken);
        });
    }

    // ------------------------------------------------------------------------------------------------
    // Building blocks
    // ------------------------------------------------------------------------------------------------

    private async Task<PlanCatalog> LoadPlansAsync(CallScope scope)
    {
        var familyId = "handle:" + _options.Value.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlanDto>();
        var complete = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                var currentPage = page;
                items = await Invoke("ListProductsForProductFamily",
                    token => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = currentPage,
                        PerPage = PlanPageSize,
                    }, _readOptions, token),
                    scope.ReadToken, scope.CallerAborted);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError(
                            "Maxio rejected the configured product family (Maxio:ProductFamilyHandle) with HTTP {Status}; no plans can be offered",
                            (int)ex.StatusCode);
                        return new BillingException(503, "Subscription plans are not available right now.", innerException: ex);
                    },
                    otherwise: raw => FromProviderStatus("ListProductsForProductFamily", ex.StatusCode, ErrorsFrom(raw), ex));
            }

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(ToPlanDto(product));
            }

            if (items.Count < PlanPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Plan list for the configured family hit the {MaxPages}-page cap; returning a partial list",
                MaxPlanPages);
        }

        return new PlanCatalog(plans, complete);
    }

    /// <summary>
    /// Maxio charges the first period at signup; with automatic collection and no card on file it refuses
    /// ("No payment method was on file"). Subscriptions are therefore invoice-billed. Which value is legal
    /// depends on the site's architecture: <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on
    /// statement-based sites.
    /// </summary>
    private async Task<CollectionMethod> GetCardlessCollectionMethodAsync(CallScope scope)
    {
        if (_cardlessCollectionMethod is { } known)
        {
            return known;
        }

        await _siteGate.WaitAsync(scope.ReadToken);
        try
        {
            if (_cardlessCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = await Invoke("ReadSite", t => _client.Sites.ReadSite(_readOptions, t), scope.ReadToken, scope.CallerAborted);
            var relationshipInvoicing = site.Site?.RelationshipInvoicingEnabled;
            if (relationshipInvoicing is null)
            {
                throw new BillingException(502, "The billing provider returned an unusable site record.");
            }

            _cardlessCollectionMethod = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with payment collection method {Method}",
                relationshipInvoicing.Value ? "Relationship Invoicing" : "statement-based invoicing", _cardlessCollectionMethod.Value);
            return _cardlessCollectionMethod;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    /// <summary>The plan the caller named, from the family's plan list (the only legal set).</summary>
    private async Task<SubscriptionPlanDto> ResolvePlanAsync(string planHandle, CallScope scope)
    {
        var catalog = await LoadPlansAsync(scope);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null)
        {
            return plan;
        }

        if (!catalog.IsComplete)
        {
            throw new BillingException(503, "The plan list could not be loaded completely; please retry.");
        }

        throw new BillingException(400, $"'{planHandle}' is not an available subscription plan.");
    }

    /// <summary>The caller's Maxio customer, or null when Maxio has none with their reference.</summary>
    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token, CancellationToken callerAborted)
    {
        // Only a 404 means "no such customer". Every other failure goes through the shared ladder as an
        // error, so a 401, a 5xx or an unreadable body can never be mistaken for absence and trigger a create.
        var response = await Invoke<CustomerResponse?>("ReadCustomerByReference", async t =>
            {
                try
                {
                    return await _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = reference }, _readOptions, t);
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            token, callerAborted);

        if (response is null)
        {
            return null;
        }

        var customer = response.Customer;
        if (customer?.Id is null)
        {
            throw new BillingException(502, "The billing provider returned an unusable customer record.");
        }

        if (!string.Equals(customer.Reference, reference, StringComparison.Ordinal))
        {
            _logger.LogError("Maxio customer lookup returned customer {CustomerId} whose reference does not match the caller",
                customer.Id);
            throw new BillingException(502, "The billing provider returned an unexpected customer record.");
        }

        return customer;
    }

    /// <summary>Finds the caller's Maxio customer, creating it once when none exists.</summary>
    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CallScope scope)
    {
        var existing = await FindCustomerAsync(reference, scope.ReadToken, scope.CallerAborted);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = NamesFor(email);
        try
        {
            var response = await Invoke("CreateCustomer",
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
                }, _writeOnce, token),
                scope.WriteToken, scope.CallerAborted);

            if (response.Customer?.Id is not null)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId}", response.Customer.Id);
                return response.Customer;
            }
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var failure = ex.Error.Match(
                onCustomerErrorResponseModel: body => Refused("CreateCustomer", ex.StatusCode, ErrorsFrom(body), ex),
                otherwise: raw => FromProviderStatus("CreateCustomer", ex.StatusCode, ErrorsFrom(raw), ex));

            if (failure.StatusCode != 422)
            {
                throw failure;
            }

            // A refusal can mean a concurrent request took the reference first: settle by reading, once.
            var raced = await FindCustomerOrNullAsync(reference);
            if (raced is not null)
            {
                return raced;
            }

            throw failure;
        }
        catch (MaxioUnreachableException ex)
        {
            return await ReconcileAsync(ex, "CreateCustomer", token => FindCustomerAsync(reference, token, CancellationToken.None));
        }

        return await ReconcileAsync(null, "CreateCustomer", token => FindCustomerAsync(reference, token, CancellationToken.None));
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken token,
        CancellationToken callerAborted)
    {
        var items = await Invoke("ListCustomerSubscriptions",
            t => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, _readOptions, t),
            token, callerAborted);

        if (items.Count >= LargeSubscriptionListThreshold)
        {
            _logger.LogWarning("Maxio customer {CustomerId} returned {Count} subscriptions in one list",
                customerId, items.Count);
        }

        return items
            .Select(i => i?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken token, CancellationToken callerAborted)
    {
        var response = await Invoke("ReadSubscription",
            t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, _readOptions, t),
            token, callerAborted);

        return response.Subscription?.Id is not null
            ? response.Subscription
            : throw new BillingException(502, "The billing provider returned an unusable subscription record.");
    }

    /// <summary>
    /// Ownership check: the subscription must be one Maxio lists for the caller's own customer. Anything else
    /// is reported as not found, so other shoppers' subscription ids are not revealed.
    /// </summary>
    private async Task<Subscription> FindOwnedSubscriptionAsync(string userName, int subscriptionId, CallScope scope)
    {
        var customer = await FindCustomerAsync(userName, scope.ReadToken, scope.CallerAborted);
        if (customer is not null)
        {
            var owned = (await ListSubscriptionsAsync(customer.Id!.Value, scope.ReadToken, scope.CallerAborted))
                .FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
            {
                return owned;
            }
        }

        throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
    }

    /// <summary>
    /// After a write whose outcome is unknown: one read on a fresh, short budget. A match is the success; no
    /// match (or a failed read) leaves the outcome unknown — reported as 504, never as success.
    /// </summary>
    private async Task<T> ReconcileAsync<T>(Exception? cause, string operation, Func<CancellationToken, Task<T?>> read)
        where T : class
    {
        _logger.LogWarning(cause, "Maxio {Operation}: outcome unknown, checking whether it took effect", operation);

        using var cts = new CancellationTokenSource(ReconcileBudget);
        T? found = null;
        try
        {
            found = await read(cts.Token);
        }
        catch (Exception ex) when (ex is BillingException or MaxioUnreachableException)
        {
            _logger.LogError(ex, "Maxio {Operation}: the confirming read failed", operation);
        }

        if (found is not null)
        {
            _logger.LogInformation("Maxio {Operation}: confirmed it took effect", operation);
            return found;
        }

        _logger.LogError("Maxio {Operation}: outcome could not be confirmed", operation);
        throw new BillingException(504,
            "The billing provider did not confirm the outcome of this request. It is safe to retry the same request.",
            outcomeUnknown: true, innerException: cause);
    }

    private async Task<Customer?> FindCustomerOrNullAsync(string reference)
    {
        using var cts = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await FindCustomerAsync(reference, cts.Token, CancellationToken.None);
        }
        catch (Exception ex) when (ex is BillingException or MaxioUnreachableException)
        {
            return null;
        }
    }

    private async Task<Subscription?> ReadSubscriptionOrNullAsync(int subscriptionId)
    {
        using var cts = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, cts.Token, CancellationToken.None);
        }
        catch (Exception ex) when (ex is BillingException or MaxioUnreachableException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Error boundary — one ladder for every SDK call
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs one SDK call and converts the SDK's failure family into <see cref="BillingException"/> (provider
    /// answered) or <see cref="MaxioUnreachableException"/> (no usable answer). Typed Case-A errors
    /// (<c>ApiException&lt;{Operation}Error&gt;</c>) pass through for the call site to read.
    /// </summary>
    private async Task<T> Invoke<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken token,
        CancellationToken callerAborted)
    {
        try
        {
            return await call(token);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderStatus(operation, ex.StatusCode, ErrorsFrom(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Maxio {Operation} returned HTTP {Status} with a body that did not match {TargetType}",
                operation, (int)ex.StatusCode, ex.TargetType.Name);
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                // The provider acted but the answer is unreadable: the outcome is unknown.
                throw new MaxioUnreachableException(operation, timedOut: false, ex);
            }

            throw FromProviderStatus(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio {Operation} received no response within {Timeout}", operation, ex.Timeout);
            throw new MaxioUnreachableException(operation, timedOut: true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex.InnerException, "Maxio {Operation} could not be completed: connection failure", operation);
            throw new MaxioUnreachableException(operation, timedOut: false, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Maxio {Operation}: credentials are not configured", operation);
            throw new BillingException(502, "The billing provider is unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!callerAborted.IsCancellationRequested && token.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} did not finish within the call budget", operation);
            throw new MaxioUnreachableException(operation, timedOut: true, ex);
        }
    }

    private BillingException Refused(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception ex)
    {
        if ((int)status is 401 or 403 or 429 || (int)status >= 500)
        {
            return FromProviderStatus(operation, status, errors, ex);
        }

        _logger.LogWarning("Maxio {Operation} refused the request with HTTP {Status}: {Errors}",
            operation, (int)status, string.Join("; ", errors));
        return new BillingException(422, "The billing provider refused the request.", errors, innerException: ex);
    }

    private BillingException FromProviderStatus(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception ex)
    {
        var code = (int)status;
        switch (code)
        {
            case 401:
            case 403:
                _logger.LogError("Maxio {Operation} rejected our credentials with HTTP {Status}", operation, code);
                return new BillingException(502, "The billing provider is unavailable.", innerException: ex);
            case 429:
                _logger.LogWarning("Maxio {Operation} rate-limited the request: {Errors}", operation, string.Join("; ", errors));
                return new BillingException(503, "The billing provider is busy. Please retry shortly.", innerException: ex);
            case 404:
                _logger.LogWarning("Maxio {Operation} returned HTTP 404", operation);
                return new BillingException(404, "The requested billing record was not found.", innerException: ex);
            case >= 400 and < 500:
                _logger.LogWarning("Maxio {Operation} refused the request with HTTP {Status}: {Errors}",
                    operation, code, string.Join("; ", errors));
                return new BillingException(422, "The billing provider refused the request.", errors, innerException: ex);
            default:
                _logger.LogError("Maxio {Operation} failed with HTTP {Status}", operation, code);
                return new BillingException(502, "The billing provider failed to process the request.", innerException: ex);
        }
    }

    private static async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (MaxioUnreachableException ex)
        {
            throw ex.TimedOut
                ? new BillingException(504, "The billing provider did not respond in time. Please retry.", innerException: ex)
                : new BillingException(502, "The billing provider could not be reached. Please retry.", innerException: ex);
        }
    }

    private static IReadOnlyList<string> ErrorsFrom(RawError raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsString());
            return ErrorsFrom(document.RootElement);
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> ErrorsFrom(JsonElement root)
    {
        var errors = new List<string>();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        if (root.TryGetProperty("errors", out var list))
        {
            CollectStrings(list, errors);
        }

        if (root.TryGetProperty("error", out var single))
        {
            CollectStrings(single, errors);
        }

        return errors;
    }

    private static void CollectStrings(JsonElement element, List<string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                into.Add(element.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectStrings(item, into);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectStrings(property.Value, into);
                }
                break;
        }
    }

    private static IReadOnlyList<string> ErrorsFrom(CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        if (body.Errors.TryGetListOfString(out var list))
        {
            return list;
        }

        if (body.Errors.TryGetCustomerError(out var customerError) && customerError.Customer is not null)
        {
            return new[] { customerError.Customer };
        }

        return body.Errors.TryGetUnknown(out var unknown) ? CollectAll(unknown) : Array.Empty<string>();
    }

    private static IReadOnlyList<string> ErrorsFrom(MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse body)
    {
        if (body.TryGetErrorListResponseModel(out var list))
        {
            return list.Errors;
        }

        if (body.TryGetSingleErrorResponseModel(out var single))
        {
            return new[] { single.Error };
        }

        return body.TryGetUnknown(out var unknown) ? ErrorsFrom(unknown) : Array.Empty<string>();
    }

    private static IReadOnlyList<string> CollectAll(JsonElement element)
    {
        var errors = new List<string>();
        CollectStrings(element, errors);
        return errors;
    }

    private void LogProviderRequestId(HttpResponseMessage response, HookContext context)
    {
        if (_logger.IsEnabled(LogLevel.Debug) && response.Headers.TryGetValues(RequestIdHeader, out var values))
        {
            _logger.LogDebug("Maxio {Method} {Path} answered {Status}; provider request id {RequestId}",
                context.Method, context.Uri.AbsolutePath, (int)response.StatusCode, string.Join(",", values));
        }
    }

    // ------------------------------------------------------------------------------------------------
    // Mapping
    // ------------------------------------------------------------------------------------------------

    private static Subscription? FindHeldSubscription(IEnumerable<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => IsOnPlan(s, planHandle) && s.State is not null && HeldStates.Contains(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    private static bool IsOnPlan(Subscription subscription, string planHandle) =>
        string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal);

    private static bool IsCanceled(Subscription subscription) =>
        subscription.State is not null && subscription.State == SubscriptionState.Canceled;

    private static (string FirstName, string LastName) NamesFor(string email)
    {
        var at = email.IndexOf('@');
        var local = at > 0 ? email[..at] : email;
        return (string.IsNullOrWhiteSpace(local) ? "eShop" : local, "eShopOnWeb Shopper");
    }

    private static SubscriptionPlanDto ToPlanDto(Product product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents is long cents ? cents / 100m : null,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
    };

    internal static SubscriptionDto ToSubscriptionDto(Subscription subscription) => new()
    {
        Id = subscription.Id!.Value,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        State = subscription.State?.Value,
        IsActive = subscription.State is not null && HeldStates.Contains(subscription.State),
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Price = (subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents) is long cents ? cents / 100m : null,
        Currency = subscription.Currency,
        NextBillingAt = IsCanceled(subscription) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CanceledAt = subscription.CanceledAt,
        CreatedAt = subscription.CreatedAt,
    };

    /// <summary>
    /// The call budget for one flow. Reads stop on the budget or when the caller disconnects; writes stop on the
    /// budget alone so a disconnect never abandons a write the provider may already be acting on.
    /// </summary>
    private sealed class CallScope : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _linked;

        public CallScope(CancellationToken callerAborted)
        {
            CallerAborted = callerAborted;
            _budget = new CancellationTokenSource(CallBudget);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, callerAborted);
        }

        public CancellationToken CallerAborted { get; }

        public CancellationToken ReadToken => _linked.Token;

        public CancellationToken WriteToken => _budget.Token;

        public void Dispose()
        {
            _linked.Dispose();
            _budget.Dispose();
        }
    }
}
