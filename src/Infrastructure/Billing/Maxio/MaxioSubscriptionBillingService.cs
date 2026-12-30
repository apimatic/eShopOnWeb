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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> on Maxio Advanced Billing. The only class that talks to the SDK.
/// <list type="bullet">
/// <item>Every write is sent once (<see cref="WriteOnce"/>: SDK retries off); reads keep the client's retries.</item>
/// <item>Every public operation runs on one total budget (<see cref="OperationBudget"/>); reads also stop when the
/// caller goes away, writes never do (a hang-up must not cut a write the provider may already have acted on).</item>
/// <item>Repeat writes (subscribe, switch, cancel, create-customer) read first, take turns per key, and settle a
/// dropped connection or timeout with one more read; no match means the outcome is unknown (HTTP 503).</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>The single retries-off options instance every write passes, so the SDK never resends one.</summary>
    internal static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(25) };

    /// <summary>Total time one API operation may spend on Maxio calls, retries and backoff included.</summary>
    internal static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);

    /// <summary>Budget of the read that settles a write whose outcome is unknown.</summary>
    internal static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    internal const int PlanPageSize = 200;
    internal const int MaxPlanPages = 10;

    /// <summary>States in which the shopper still holds the subscription (it bills, or will).</summary>
    private static readonly SubscriptionState[] LiveStates =
    {
        SubscriptionState.Active,
        SubscriptionState.Trialing,
        SubscriptionState.Assessing,
        SubscriptionState.Pending,
        SubscriptionState.AwaitingSignup,
        SubscriptionState.SoftFailure,
        SubscriptionState.PastDue,
    };

    private static readonly IReadOnlyList<string> NoErrors = Array.Empty<string>();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    // The site's invoice-style collection method, read once per process (the site architecture does not change at runtime).
    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private CollectionMethod? _invoiceCollectionMethod;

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

    // ------------------------------------------------------------------ plans

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = new Budget(cancellationToken);
        return await Guard("list plans", budget, cancellationToken, () => ReadCatalogAsync(budget));
    }

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(Budget budget)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle;
        var plans = new List<SubscriptionPlan>();
        var reachedEnd = false;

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
                    cancellationToken: budget.Reads);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Our configuration names a family the site does not have: not the caller's fault.
                _logger.LogError("Maxio product family configured in Maxio:ProductFamilyHandle was not found (HTTP 404).");
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The subscription plan catalog is not available.", innerException: ex);
            }

            foreach (var product in products.Select(p => p.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    continue;

                if (product.RequireCreditCard == true)
                    _logger.LogDebug("Maxio plan {PlanHandle} requires a payment method; subscribe sends none.", product.Handle);

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.ToString()));
            }

            // A short (or empty) page is the last one.
            if (products.Count < PlanPageSize)
            {
                reachedEnd = true;
                break;
            }
        }

        if (!reachedEnd)
            _logger.LogWarning("Maxio plan catalog paging stopped at the {MaxPages}-page cap; the plan list is truncated.", MaxPlanPages);

        return new SubscriptionPlanCatalog(plans, IsTruncated: !reachedEnd);
    }

    /// <summary>
    /// Cross-operation invariant: a plan handle sent to create/update must be one the configured family offers.
    /// </summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, Budget budget)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest, "A plan handle is required.");

        var catalog = await ReadCatalogAsync(budget);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
            return plan;

        if (catalog.IsTruncated)
        {
            // We could not see the whole catalog, so "not offered" would be a guess.
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                "The plan catalog could not be read completely; try again later.");
        }

        throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest,
            $"Plan '{planHandle}' is not offered. Offered plans: {string.Join(", ", catalog.Plans.Select(p => p.Handle))}.");
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionWriteResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        using var budget = new Budget(cancellationToken);

        return await Guard("subscribe", budget, cancellationToken, async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, budget);

            // Two copies of the same shopper's subscribe (a double-click) take turns: the second one finds the first's
            // subscription in the read below instead of creating another.
            return await _turns.TakeAsync("subscribe|" + customer.Reference, async () =>
            {
                var customerId = await EnsureCustomerAsync(customer, budget);

                var existing = FindLiveOnPlan(await ListCustomerSubscriptionsAsync(customerId, budget.Reads), plan.Handle);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe repeat: Maxio customer {CustomerId} already holds live subscription {SubscriptionId} on {PlanHandle}.",
                        customerId, existing.Id, plan.Handle);
                    return new SubscriptionWriteResult(Map(existing), BillingWriteOutcome.AlreadyInEffect);
                }

                return await CreateSubscriptionAsync(customerId, plan.Handle, budget);
            }, budget.Reads);
        });
    }

    private async Task<SubscriptionWriteResult> CreateSubscriptionAsync(int customerId, string planHandle, Budget budget)
    {
        // No payment method is captured, so the subscription is billed by invoice instead of charged automatically
        // (automatic collection charges the signup balance at once and is refused with no card on file).
        var collectionMethod = await GetInvoiceCollectionMethodAsync(budget.Reads);

        budget.EnsureTimeLeftForWrite();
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
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                requestOptions: WriteOnce,
                cancellationToken: budget.Writes);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex, budget))
        {
            _logger.LogError(ex, "Maxio create subscription for customer {CustomerId} on {PlanHandle}: no answer; reconciling.", customerId, planHandle);
            var found = await ReconcileAsync(ct => ListCustomerSubscriptionsAsync(customerId, ct), list => FindLiveOnPlan(list, planHandle), ex);
            _logger.LogInformation("Maxio subscription {SubscriptionId} confirmed after an unknown outcome.", found.Id);
            return new SubscriptionWriteResult(Map(found), BillingWriteOutcome.ConfirmedAfterUnknownOutcome);
        }

        var created = response.Subscription is { Id: not null } subscription ? subscription : throw Malformed("create subscription");
        var result = Map(created);
        if (created.PaymentCollectionMethod is not null && created.PaymentCollectionMethod != collectionMethod)
            _logger.LogWarning("Maxio subscription {SubscriptionId} has collection method {Actual}; {Sent} was sent.", result.Id, created.PaymentCollectionMethod.ToString(), collectionMethod.ToString());
        if (!result.IsActive)
            _logger.LogWarning("Maxio subscription {SubscriptionId} was created in state {State}.", result.Id, result.State);
        _logger.LogInformation("Maxio subscription {SubscriptionId} created for customer {CustomerId} on {PlanHandle}.", result.Id, customerId, planHandle);
        return new SubscriptionWriteResult(result, BillingWriteOutcome.Performed);
    }

    /// <summary>
    /// The non-automatic collection method valid on this site: <c>remittance</c> on a Relationship Invoicing site,
    /// <c>invoice</c> on a (legacy) Statements site. Read from the site once and cached; an unknown answer is never guessed.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_invoiceCollectionMethod is { } cached)
            return cached;

        await _siteLock.WaitAsync(cancellationToken);
        try
        {
            if (_invoiceCollectionMethod is { } raced)
                return raced;

            var site = (await _client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;
            var method = site?.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                null => null,
            };
            if (method is null)
            {
                _logger.LogError("Maxio site did not report whether Relationship Invoicing is enabled; cannot choose a collection method.");
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing site configuration could not be determined.");
            }

            _logger.LogInformation("Maxio site (test: {IsTest}, default collection: {Default}) uses collection method {Method} for new subscriptions.",
                site!.Test, site.DefaultPaymentCollectionMethod, method.ToString());
            _invoiceCollectionMethod = method;
            return method;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    private static Subscription? FindLiveOnPlan(IReadOnlyList<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => s.Id is not null
                        && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)
                        && IsLive(s.State))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();

    // ------------------------------------------------------------------ customer

    /// <summary>Finds the shopper's Maxio customer by reference; creates it only when none exists.</summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, Budget budget)
    {
        var existingId = await FindCustomerIdAsync(customer.Reference, budget.Reads);
        if (existingId is int id)
            return id;

        var (firstName, lastName) = NamesFor(customer);
        budget.EnsureTimeLeftForWrite();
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
                            FirstName = firstName,
                            LastName = lastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                requestOptions: WriteOnce,
                cancellationToken: budget.Writes);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex, budget))
        {
            _logger.LogError(ex, "Maxio create customer: no answer; reconciling by reference.");
            var found = await TryReadAsync(ct => FindCustomerIdAsync(customer.Reference, ct));
            if (found is int foundId)
                return foundId;
            throw OutcomeUnknown(ex);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The reference may have been taken meanwhile (one customer per reference): if so, that customer is the answer.
            var raced = await TryReadAsync(ct => FindCustomerIdAsync(customer.Reference, ct));
            if (raced is int racedId)
                return racedId;
            throw;
        }

        var created = response.Customer?.Id ?? throw Malformed("create customer");
        _logger.LogInformation("Maxio customer {CustomerId} created.", created);
        return created;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var found = response.Customer;
        if (found?.Id is not int id)
            throw Malformed("customer lookup");
        if (found.Reference is not null && !string.Equals(found.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw Malformed("customer lookup (reference mismatch)");
        return id;
    }

    private static (string FirstName, string LastName) NamesFor(BillingCustomer customer)
    {
        // eShopOnWeb accounts carry no personal names; Maxio requires both. Use the e-mail local part.
        var source = string.IsNullOrWhiteSpace(customer.Email) ? customer.UserName : customer.Email;
        var at = source.IndexOf('@');
        var local = at > 0 ? source[..at] : source;
        return (string.IsNullOrWhiteSpace(local) ? "eShop" : local, "eShopOnWeb");
    }

    // ------------------------------------------------------------------ list mine

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        using var budget = new Budget(cancellationToken);

        return await Guard("list subscriptions", budget, cancellationToken, async () =>
        {
            var customerId = await FindCustomerIdAsync(customer.Reference, budget.Reads);
            if (customerId is null)
                return (IReadOnlyList<CustomerSubscription>)Array.Empty<CustomerSubscription>();

            var subscriptions = await ListCustomerSubscriptionsAsync(customerId.Value, budget.Reads);
            return subscriptions.Where(s => s.Id is not null).Select(Map).OrderByDescending(s => s.Id).ToList();
        });
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);
        return responses.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    /// <summary>
    /// Cross-operation invariant: a subscription id sent to update/cancel must be one listed for the caller's own customer.
    /// Returns that subscription as currently listed.
    /// </summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(BillingCustomer customer, int subscriptionId, Budget budget)
    {
        var customerId = await FindCustomerIdAsync(customer.Reference, budget.Reads);
        if (customerId is not null)
        {
            var owned = (await ListCustomerSubscriptionsAsync(customerId.Value, budget.Reads)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
                return owned;
        }

        throw new SubscriptionBillingException(SubscriptionBillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    // ------------------------------------------------------------------ switch

    public async Task<SubscriptionWriteResult> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        using var budget = new Budget(cancellationToken);

        return await Guard("switch plan", budget, cancellationToken, async () =>
        {
            var plan = await RequireOfferedPlanAsync(newPlanHandle, budget);

            return await _turns.TakeAsync("subscription|" + subscriptionId, async () =>
            {
                var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, budget);

                if (IsOnPlan(current, plan.Handle))
                    return new SubscriptionWriteResult(Map(current), BillingWriteOutcome.AlreadyInEffect);

                if (!IsLive(current.State))
                {
                    throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Conflict,
                        $"Subscription {subscriptionId} is {current.State?.ToString() ?? "not active"} and cannot change plan.");
                }

                budget.EnsureTimeLeftForWrite();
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
                                    ProductHandle = plan.Handle,
                                    // ProductChangeDelayed left null: the product changes at once.
                                    // DeferSignup defaults to false in the model; null keeps it off the wire.
                                    DeferSignup = null,
                                },
                            },
                        },
                        requestOptions: WriteOnce,
                        cancellationToken: budget.Writes);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex, budget))
                {
                    _logger.LogError(ex, "Maxio switch of subscription {SubscriptionId} to {PlanHandle}: no answer; reconciling.", subscriptionId, plan.Handle);
                    var found = await ReconcileAsync(ct => ReadSubscriptionAsync(subscriptionId, ct), s => IsOnPlan(s, plan.Handle) ? s : null, ex);
                    return new SubscriptionWriteResult(Map(found), BillingWriteOutcome.ConfirmedAfterUnknownOutcome);
                }

                var updated = response.Subscription ?? throw Malformed("update subscription");
                if (!IsOnPlan(updated, plan.Handle))
                {
                    // Accepted, but the product did not change (e.g. the site scheduled it instead): do not report success.
                    _logger.LogError("Maxio accepted the switch of subscription {SubscriptionId} but it is on {Actual} (pending {Pending}), not {PlanHandle}.",
                        subscriptionId, updated.Product?.Handle, updated.NextProductHandle, plan.Handle);
                    throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                        "The billing system did not apply the plan change immediately.");
                }

                _logger.LogInformation("Maxio subscription {SubscriptionId} switched to {PlanHandle}.", subscriptionId, plan.Handle);
                return new SubscriptionWriteResult(Map(updated), BillingWriteOutcome.Performed);
            }, budget.Reads);
        });
    }

    private static bool IsOnPlan(Subscription subscription, string planHandle) =>
        string.Equals(subscription.Product?.Handle, planHandle, StringComparison.Ordinal);

    // ------------------------------------------------------------------ cancel

    public async Task<SubscriptionWriteResult> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        using var budget = new Budget(cancellationToken);

        return await Guard("cancel", budget, cancellationToken, async () =>
        {
            return await _turns.TakeAsync("subscription|" + subscriptionId, async () =>
            {
                var current = await RequireOwnedSubscriptionAsync(customer, subscriptionId, budget);
                if (current.State == SubscriptionState.Canceled)
                    return new SubscriptionWriteResult(Map(current), BillingWriteOutcome.AlreadyInEffect);

                budget.EnsureTimeLeftForWrite();
                SubscriptionResponse response;
                try
                {
                    // No body: no schedule options, so the cancellation is immediate.
                    response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        requestOptions: WriteOnce,
                        cancellationToken: budget.Writes);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex, budget))
                {
                    _logger.LogError(ex, "Maxio cancel of subscription {SubscriptionId}: no answer; reconciling.", subscriptionId);
                    var found = await ReconcileAsync(ct => ReadSubscriptionAsync(subscriptionId, ct), s => s.State == SubscriptionState.Canceled ? s : null, ex);
                    return new SubscriptionWriteResult(Map(found), BillingWriteOutcome.ConfirmedAfterUnknownOutcome);
                }
                catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    // "Already canceled" (e.g. canceled elsewhere meanwhile) is the state we wanted.
                    var now = await TryReadAsync(ct => ReadSubscriptionAsync(subscriptionId, ct));
                    if (now?.State == SubscriptionState.Canceled)
                        return new SubscriptionWriteResult(Map(now), BillingWriteOutcome.AlreadyInEffect);
                    throw;
                }

                var canceled = response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, budget.Reads);
                _logger.LogInformation("Maxio subscription {SubscriptionId} canceled (state {State}).", subscriptionId, canceled.State?.ToString());
                return new SubscriptionWriteResult(Map(canceled), BillingWriteOutcome.Performed);
            }, budget.Reads);
        });
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: cancellationToken);
        return response.Subscription ?? throw Malformed("read subscription");
    }

    // ------------------------------------------------------------------ outcome handling

    /// <summary>A write whose connection failed or timed out after it may have reached Maxio.</summary>
    private static bool IsUnknownOutcome(Exception ex, Budget budget) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || (ex is OperationCanceledException && budget.Expired);

    /// <summary>
    /// The one read that settles a write whose outcome is unknown: a match is the success; no match (or a failed read)
    /// keeps the error, reported as "outcome unknown". Never resends the write.
    /// </summary>
    private async Task<TResult> ReconcileAsync<TRead, TResult>(
        Func<CancellationToken, Task<TRead>> read, Func<TRead, TResult?> match, Exception writeFailure)
        where TResult : class
    {
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            var matched = match(await read(cts.Token));
            if (matched is not null)
                return matched;
        }
        catch (Exception readFailure) when (readFailure is SdkException or OperationCanceledException or SubscriptionBillingException)
        {
            _logger.LogError(readFailure, "Maxio reconciliation read failed.");
        }

        throw OutcomeUnknown(writeFailure);
    }

    private static SubscriptionBillingException OutcomeUnknown(Exception writeFailure) =>
        new(SubscriptionBillingErrorKind.OutcomeUnknown,
            "The billing system did not confirm the change in time; its outcome is unknown. Check GET /api/my-subscriptions before retrying.",
            innerException: writeFailure);

    /// <summary>A best-effort read after a refusal; any failure leaves the refusal standing.</summary>
    private async Task<T?> TryReadAsync<T>(Func<CancellationToken, Task<T>> read)
    {
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            return await read(cts.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or SubscriptionBillingException)
        {
            _logger.LogWarning(ex, "Maxio follow-up read failed.");
            return default;
        }
    }

    /// <summary>
    /// The boundary every public operation runs inside: translates every SDK failure into
    /// <see cref="SubscriptionBillingException"/>. The caller's own cancellation passes through untouched.
    /// </summary>
    private async Task<T> Guard<T>(string operation, Budget budget, CancellationToken callerToken, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && budget.Expired)
        {
            _logger.LogError(ex, "Maxio {Operation}: the {Budget}s budget ran out.", operation, OperationBudget.TotalSeconds);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                "The billing system did not answer in time; nothing was changed.", innerException: ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    private SubscriptionBillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onErrorListResponseModel: m => m.Errors,
                    otherwise: _ => NoErrors));
            case ApiException<UpdateSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onErrorListResponseModel: m => m.Errors,
                    otherwise: _ => NoErrors));
            case ApiException<CreateCustomerError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onCustomerErrorResponseModel: m => CustomerErrors(m),
                    otherwise: _ => NoErrors));
            case ApiException<CancelSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onCancelSubscriptionErrorResponse: body => body.Match(
                        onErrorListResponseModel: m => m.Errors,
                        onSingleErrorResponseModel: m => new[] { m.Error },
                        otherwise: _ => NoErrors),
                    onNoContent: _ => NoErrors,
                    otherwise: _ => NoErrors));
            case ApiException<ListProductsForProductFamilyError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onString: s => new[] { s },
                    otherwise: _ => NoErrors));
            case ResponseDeserializationException e when (int)e.StatusCode is >= 200 and < 300:
                _logger.LogError(e, "Maxio {Operation}: HTTP {Status} body could not be read as {TargetType}.", operation, (int)e.StatusCode, e.TargetType.Name);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing system returned a response that could not be processed.", innerException: e);
            case ApiException e: // RawError (Case B) operations, and unreadable error bodies
                return FromStatus(operation, e, NoErrors);
            case SdkTimeoutException e:
                _logger.LogError(e, "Maxio {Operation}: no answer within {Timeout}.", operation, e.Timeout);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "The billing system did not answer in time; nothing was changed.", innerException: e);
            case SdkConnectionException e:
                _logger.LogError(e, "Maxio {Operation}: billing system unreachable.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "The billing system is unreachable; nothing was changed.", innerException: e);
            case AuthSchemeException e:
                _logger.LogError(e, "Maxio {Operation}: credentials are not configured.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing integration is misconfigured.", innerException: e);
            default:
                _logger.LogError(ex, "Maxio {Operation}: unexpected SDK failure.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing system request failed.", innerException: ex);
        }
    }

    private SubscriptionBillingException FromStatus(string operation, ApiException ex, IReadOnlyList<string> providerErrors)
    {
        var status = (int)ex.StatusCode;
        var detail = providerErrors.Count == 0 ? string.Empty : string.Join("; ", providerErrors);

        switch (status)
        {
            case 401 or 403:
                // OUR credentials — the caller did nothing wrong.
                _logger.LogError("Maxio {Operation}: HTTP {Status} — the API key was rejected.", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing system rejected our credentials.", innerException: ex);
            case 429:
                _logger.LogWarning("Maxio {Operation}: HTTP 429 — rate limited.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "The billing system is busy; try again shortly.", innerException: ex);
            case 404:
                _logger.LogWarning("Maxio {Operation}: HTTP 404.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.NotFound,
                    "The requested billing record was not found.", innerException: ex);
            case 400 or 409 or 422:
                _logger.LogWarning("Maxio {Operation}: HTTP {Status}: {ProviderErrors}", operation, status, detail);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                    detail.Length == 0 ? "The billing system refused the request." : $"The billing system refused the request: {detail}",
                    providerErrors, ex);
            default:
                _logger.LogError("Maxio {Operation}: HTTP {Status}: {ProviderErrors}", operation, status, detail);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing system request failed.", innerException: ex);
        }
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponseModel model) =>
        model.Errors is null
            ? NoErrors
            : model.Errors.Match(
                onCustomerError: e => e.Customer is null ? NoErrors : new[] { e.Customer },
                onListOfString: list => list,
                otherwise: _ => NoErrors);

    private SubscriptionBillingException Malformed(string operation)
    {
        _logger.LogError("Maxio {Operation}: a success response lacked a required field.", operation);
        return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
            "The billing system returned an incomplete response.");
    }

    // ------------------------------------------------------------------ mapping

    private static bool IsLive(SubscriptionState? state) => state is not null && LiveStates.Any(s => s == state);

    private static CustomerSubscription Map(Subscription s) => new(
        Id: s.Id ?? 0,
        State: s.State?.ToString() ?? "unknown",
        IsActive: IsLive(s.State),
        PlanHandle: s.Product?.Handle,
        PlanName: s.Product?.Name,
        PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
        NextBillingAt: s.State == SubscriptionState.Canceled ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
        CanceledAt: s.CanceledAt,
        PendingPlanHandle: s.NextProductHandle,
        PaymentCollectionMethod: s.PaymentCollectionMethod?.ToString());

    /// <summary>
    /// The total time budget of one public operation. Reads stop at the budget or when the caller goes away;
    /// writes stop only at the budget.
    /// </summary>
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _total;
        private readonly CancellationTokenSource _reads;

        public Budget(CancellationToken callerToken)
        {
            _total = new CancellationTokenSource(OperationBudget);
            _reads = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _total.Token);
        }

        public CancellationToken Reads => _reads.Token;
        public CancellationToken Writes => _total.Token;
        public bool Expired => _total.IsCancellationRequested;

        /// <summary>
        /// Called right before a write: when the budget is already spent the write is not sent at all, so the caller
        /// gets "nothing was changed" (via <see cref="Guard{T}"/>) rather than an unknown outcome.
        /// </summary>
        public void EnsureTimeLeftForWrite() => _total.Token.ThrowIfCancellationRequested();

        public void Dispose()
        {
            _reads.Dispose();
            _total.Dispose();
        }
    }
}
