using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the system of record.
/// The single class that talks to the Maxio SDK: every call goes through one request budget and one
/// error-translation ladder, and every write converges on a key derived from what the shopper asked for.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int ProductPageSize = 200;          // provider maximum per page
    internal const int MaxProductPages = 10;           // page cap: the backstop for the hand-driven loop
    internal const int SubscriptionListPartialThreshold = 200;

    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ConvergeGate _gate;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        ConvergeGate gate,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _gate = gate;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        RunAsync("list-plans", cancellationToken, (readToken, _) => ReadCatalogAsync(readToken));

    public Task<CustomerSubscription> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken) =>
        RunAsync("subscribe", cancellationToken, async (readToken, writeToken) =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, readToken);

            // The customer is the parent the subscription needs: its own converge, keyed on the shopper.
            var customerId = await EnsureCustomerAsync(shopper, writeToken);

            var prefix = $"{shopper.CustomerReference}:{plan.Handle}:";
            string? sentReference = null;
            IReadOnlyList<Subscription> seen = [];

            var subscription = await _gate.OnceAsync<Subscription>(
                $"subscribe:{shopper.CustomerReference}:{plan.Handle}",
                find: async ct =>
                {
                    seen = await ListCustomerSubscriptionsAsync(customerId, ct);
                    var held = seen.FirstOrDefault(s => s.Product?.Handle == plan.Handle && IsHeld(s.State));
                    if (held is not null)
                        return held;
                    if (sentReference is not null)
                    {
                        var byReference = await FindSubscriptionByReferenceAsync(sentReference, ct);
                        if (byReference?.Reference == sentReference)
                            return byReference;
                    }
                    return null;
                },
                write: async ct =>
                {
                    // Deterministic from provider state: a racing instance computes the same reference.
                    var ordinal = 1 + seen.Count(s => s.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true);
                    sentReference = prefix + ordinal.ToString(CultureInfo.InvariantCulture);
                    return await CreateSubscriptionAsync(customerId, plan.Handle, sentReference, ct);
                },
                writeToken,
                onReconciled: key => _logger.LogWarning("Maxio subscribe for {Key} was settled by re-reading the provider after an ambiguous write.", key));

            var result = Map(subscription);
            _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerReference} is on plan {PlanHandle} in state {State}.",
                result.Id, shopper.CustomerReference, result.PlanHandle, result.State);
            return result;
        });

    public Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingShopper shopper, CancellationToken cancellationToken) =>
        RunAsync("list-subscriptions", cancellationToken, async (readToken, _) =>
        {
            var customer = await FindCustomerAsync(shopper.CustomerReference, readToken);
            if (customer is null)
                return new CustomerSubscriptionList([], false);

            var subscriptions = await ListCustomerSubscriptionsAsync(RequireId(customer.Id, "customer"), readToken);
            return new CustomerSubscriptionList(
                subscriptions.Select(Map).ToList(),
                IsPartial: subscriptions.Count >= SubscriptionListPartialThreshold);
        });

    public Task<CustomerSubscription> SwitchPlanAsync(BillingShopper shopper, int subscriptionId, string planHandle, CancellationToken cancellationToken) =>
        RunAsync("switch-plan", cancellationToken, async (readToken, writeToken) =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, readToken);
            await RequireOwnedSubscriptionAsync(shopper, subscriptionId, readToken);

            Subscription? current = null;
            var subscription = await _gate.OnceAsync<Subscription>(
                $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return IsOnPlan(current, plan.Handle) ? current : null;
                },
                write: async ct =>
                {
                    if (!IsSwitchable(current!.State))
                        throw new SubscriptionBillingException(BillingFailureKind.Conflict,
                            $"Subscription {subscriptionId} is '{StateName(current.State)}'; only active subscriptions can switch plans.");

                    var updated = await UpdateSubscriptionProductAsync(subscriptionId, plan.Handle, ct);
                    if (IsOnPlan(updated, plan.Handle))
                        return updated;
                    var reread = await ReadSubscriptionAsync(subscriptionId, ct);
                    return IsOnPlan(reread, plan.Handle)
                        ? reread
                        : throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                            "The billing provider accepted the plan change but the subscription is not on the new plan.");
                },
                writeToken,
                onReconciled: key => _logger.LogWarning("Maxio switch for {Key} was settled by re-reading the provider.", key));

            var result = Map(subscription);
            _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerReference} switched to plan {PlanHandle}.",
                result.Id, shopper.CustomerReference, result.PlanHandle);
            return result;
        });

    public Task<CustomerSubscription> CancelAsync(BillingShopper shopper, int subscriptionId, CancellationToken cancellationToken) =>
        RunAsync("cancel", cancellationToken, async (readToken, writeToken) =>
        {
            await RequireOwnedSubscriptionAsync(shopper, subscriptionId, readToken);

            var subscription = await _gate.OnceAsync<Subscription>(
                $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return current.State == SubscriptionState.Canceled ? current : null;
                },
                write: async ct =>
                {
                    var canceled = await CancelSubscriptionAsync(subscriptionId, ct);
                    if (canceled?.State == SubscriptionState.Canceled)
                        return canceled;
                    var reread = await ReadSubscriptionAsync(subscriptionId, ct);
                    return reread.State == SubscriptionState.Canceled
                        ? reread
                        : throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                            "The billing provider accepted the cancellation but the subscription is not canceled.");
                },
                writeToken,
                onReconciled: key => _logger.LogWarning("Maxio cancel for {Key} was settled by re-reading the provider.", key));

            var result = Map(subscription);
            _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerReference} canceled.", result.Id, shopper.CustomerReference);
            return result;
        });

    // ---------------------------------------------------------------- budget

    /// <summary>
    /// One deadline per API request, shared by every Maxio call in it. Reads also stop when the caller hangs
    /// up; writes run on the budget alone so a hang-up never cuts a write the provider may already be applying.
    /// </summary>
    private async Task<T> RunAsync<T>(string operation, CancellationToken callerToken,
        Func<CancellationToken, CancellationToken, Task<T>> body)
    {
        using var budget = new CancellationTokenSource(_settings.RequestBudget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(callerToken, budget.Token);
        try
        {
            return await body(read.Token, budget.Token);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} exceeded its {Budget} budget.", operation, _settings.RequestBudget);
            throw new SubscriptionBillingException(BillingFailureKind.Timeout,
                "The billing provider did not answer in time. Retrying the same request is safe.", null, ex);
        }
    }

    // ---------------------------------------------------------------- catalog

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle;
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var items = await CallAsync("ListProductsForProductFamily",
                () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = ProductPageSize },
                    cancellationToken: ct),
                ex => ex is ApiException<ListProductsForProductFamilyError> e
                    ? e.Error.Match(
                        onString: _ => ConfigurationFault("The configured Maxio product family was not found.", e),
                        otherwise: raw => FromStatus("ListProductsForProductFamily", (int)raw.StatusCode, null, e))
                    : null);

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product is null || string.IsNullOrEmpty(product.Handle) || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(product.Handle!, product.Name ?? product.Handle!, product.Description,
                    product.PriceInCents, product.Interval, product.IntervalUnit?.Value));
            }

            if (items.Count < ProductPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
            _logger.LogWarning("Maxio plan catalog stopped at its {MaxPages}-page cap; the result is partial.", MaxProductPages);
        return new SubscriptionPlanCatalog(plans, IsPartial: !complete);
    }

    /// <summary>Cross-operation invariant: the plan must be one this application offers (the configured family).</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var handle = planHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");

        var catalog = await ReadCatalogAsync(ct);
        return catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
            ?? throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest,
                $"'{handle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- customers

    private async Task<int> EnsureCustomerAsync(BillingShopper shopper, CancellationToken ct)
    {
        var customer = await _gate.OnceAsync<Customer>(
            $"customer:{shopper.CustomerReference}",
            find: c => FindCustomerAsync(shopper.CustomerReference, c),
            write: c => CreateCustomerAsync(shopper, c),
            ct,
            onReconciled: key => _logger.LogWarning("Maxio customer for {Key} was settled by re-reading the provider.", key));
        return RequireId(customer.Id, "customer");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // only a 404 means "no such customer"; every other failure is translated below
        }
        catch (SdkException ex)
        {
            throw Translate("ReadCustomerByReference", ex);
        }

        var customer = response.Customer;
        if (customer?.Reference != reference)
            throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                "The billing provider returned a customer that does not match the lookup.");
        return customer;
    }

    private Task<Customer> CreateCustomerAsync(BillingShopper shopper, CancellationToken ct)
    {
        var (first, last) = NamesFromEmail(shopper.Email);
        return CallAsync("CreateCustomer", async () =>
            {
                var response = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = shopper.Email,
                                Reference = shopper.CustomerReference, // provider-unique: the idempotency key
                            },
                        },
                    },
                    cancellationToken: ct);
                return response.Customer;
            },
            ex => ex is ApiException<CreateCustomerError> e
                ? e.Error.Match(
                    onCustomerErrorResponseModel: body => Rejected("CreateCustomer", e, DescribeCustomerErrors(body)),
                    otherwise: raw => FromStatus("CreateCustomer", (int)raw.StatusCode, null, e))
                : null);
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await CallAsync("ListCustomerSubscriptions",
            () => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return items.Select(i => i?.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    /// <summary>Cross-operation invariant: the subscription id must be one of the caller's own subscriptions.</summary>
    private async Task RequireOwnedSubscriptionAsync(BillingShopper shopper, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(shopper.CustomerReference, ct);
        var owned = customer is not null
            && (await ListCustomerSubscriptionsAsync(RequireId(customer.Id, "customer"), ct)).Any(s => s.Id == subscriptionId);
        if (!owned)
            throw new SubscriptionBillingException(BillingFailureKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var notFound = ex.Error.Match(onNoContent: _ => true, otherwise: raw => raw.StatusCode == HttpStatusCode.NotFound);
            if (notFound)
                return null;
            throw FromStatus("FindSubscription", (int)ex.StatusCode, null, ex);
        }
        catch (SdkException ex)
        {
            throw Translate("FindSubscription", ex);
        }
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await CallAsync("ReadSubscription",
            () => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        return response.Subscription ?? throw Unreadable("ReadSubscription");
    }

    /// <summary>
    /// eShopOnWeb captures no card, so subscriptions are billed by invoice. The invoice-style collection method
    /// valid for a site depends on its architecture: <c>remittance</c> with Relationship Invoicing, <c>invoice</c>
    /// on legacy statement sites. Site architecture is account configuration, so it is read once per process
    /// (a failed read is not cached).
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is { } known)
            return known;

        await _siteGate.WaitAsync(ct);
        try
        {
            if (_collectionMethod is { } raced)
                return raced;

            var site = (await CallAsync("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
            _collectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are collected by {CollectionMethod}.",
                site.RelationshipInvoicingEnabled == true ? "Relationship Invoicing" : "statements", _collectionMethod.Value);
            return _collectionMethod;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken ct)
    {
        var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
        var response = await CallAsync("CreateSubscription",
            () => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // Invoice-based collection: no payment method is needed at signup.
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                // A POST the SDK would resend on 408/425/429/503: held at one send; the converge re-find settles it.
                requestOptions: NoRetries,
                cancellationToken: ct),
            ex => ex is ApiException<CreateSubscriptionError> e
                ? e.Error.Match(
                    onErrorListResponseModel: body => Rejected("CreateSubscription", e, string.Join(" ", body.Errors)),
                    otherwise: raw => FromStatus("CreateSubscription", (int)raw.StatusCode, null, e))
                : null);
        return response.Subscription ?? throw Unreadable("CreateSubscription");
    }

    private async Task<Subscription?> UpdateSubscriptionProductAsync(int subscriptionId, string planHandle, CancellationToken ct)
    {
        var response = await CallAsync("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription
                        {
                            ProductHandle = planHandle,
                            ProductChangeDelayed = false, // immediate product change
                        },
                    },
                },
                cancellationToken: ct),
            ex => ex is ApiException<UpdateSubscriptionError> e
                ? e.Error.Match(
                    onErrorListResponseModel: body => Rejected("UpdateSubscription", e, string.Join(" ", body.Errors)),
                    otherwise: raw => FromStatus("UpdateSubscription", (int)raw.StatusCode, null, e))
                : null);
        return response.Subscription;
    }

    private async Task<Subscription?> CancelSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await CallAsync("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, // no schedule options: immediate
                cancellationToken: ct),
            ex => ex is ApiException<CancelSubscriptionError> e
                ? e.Error.Match(
                    onCancelSubscriptionErrorResponse: body => Rejected("CancelSubscription", e, body.Match(
                        onErrorListResponseModel: list => string.Join(" ", list.Errors),
                        onSingleErrorResponseModel: single => single.Error,
                        otherwise: _ => null)),
                    onNoContent: _ => FromStatus("CancelSubscription", (int)HttpStatusCode.NotFound, null, e),
                    otherwise: raw => FromStatus("CancelSubscription", (int)raw.StatusCode, null, e))
                : null);
        return response.Subscription;
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>
    /// Runs one SDK call. A typed (Case A) error is read by the operation's own <paramref name="typed"/>
    /// translator, where its concrete error type is known; everything else goes through <see cref="Translate"/>.
    /// The caller's own cancellation is never an <see cref="SdkException"/> and propagates untouched.
    /// </summary>
    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call,
        Func<SdkException, SubscriptionBillingException?>? typed = null)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw typed?.Invoke(ex) ?? Translate(operation, ex);
        }
    }

    private SubscriptionBillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus(operation, (int)raw.StatusCode, null, raw, Truncate(SafeRead(raw.Error)));
            case ResponseDeserializationException unreadable when (int)unreadable.StatusCode is >= 200 and < 300:
                // A success we cannot read: the outcome is unknown (no status, so a write is re-found).
                _logger.LogWarning(unreadable, "Maxio {Operation} returned an unreadable {Status} body.", operation, (int)unreadable.StatusCode);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed.", null, unreadable);
            case ApiException api:
                return FromStatus(operation, (int)api.StatusCode, null, api);
            case SdkTimeoutException timeout:
                _logger.LogWarning("Maxio {Operation} timed out after {Timeout}.", operation, timeout.Timeout);
                return new SubscriptionBillingException(BillingFailureKind.Timeout,
                    "The billing provider did not answer in time. Retrying the same request is safe.", null, timeout);
            case SdkConnectionException connection:
                _logger.LogWarning(connection, "Maxio {Operation} could not reach the provider.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider could not be reached.", null, connection);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation} has no usable credentials.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                    "Billing is not available.", null, auth);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed.", operation);
                return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
                    "Billing is not available.", null, ex);
        }
    }

    private SubscriptionBillingException Rejected(string operation, ApiException ex, string? providerMessage) =>
        FromStatus(operation, (int)ex.StatusCode, string.IsNullOrWhiteSpace(providerMessage) ? null : providerMessage, ex);

    /// <summary>
    /// One mapping from provider status to failure kind. 401/403 (our credentials) and 5xx are ours, never
    /// the caller's; 429 is our quota; 404 is a miss; other 4xx are the caller's request being refused.
    /// </summary>
    private SubscriptionBillingException FromStatus(string operation, int status, string? providerMessage, Exception ex, string? logDetail = null)
    {
        _logger.LogWarning("Maxio {Operation} answered {Status}: {ProviderMessage}", operation, status, providerMessage ?? logDetail ?? "(no detail)");
        return status switch
        {
            401 or 403 => new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is not available.", status, ex),
            404 => new SubscriptionBillingException(BillingFailureKind.NotFound, "The requested billing record was not found.", status, ex),
            429 => new SubscriptionBillingException(BillingFailureKind.RateLimited, "Billing is busy; try again shortly.", status, ex),
            >= 400 and < 500 => new SubscriptionBillingException(BillingFailureKind.Rejected,
                providerMessage ?? "The billing provider rejected the request.", status, ex),
            _ => new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "The billing provider is unavailable.", status, ex),
        };
    }

    private SubscriptionBillingException ConfigurationFault(string message, ApiException ex)
    {
        _logger.LogError("Maxio configuration fault ({Status}): {Message}", (int)ex.StatusCode, message);
        return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable, "Billing is not available.", null, ex);
    }

    private SubscriptionBillingException Unreadable(string operation)
    {
        _logger.LogWarning("Maxio {Operation} returned no subscription in a successful response.", operation);
        return new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
            "The billing provider returned a response that could not be processed.");
    }

    private static string? DescribeCustomerErrors(CustomerErrorResponseModel body) =>
        body.Errors?.Match(
            onCustomerError: e => e.Customer,
            onListOfString: list => string.Join(" ", list),
            otherwise: _ => null);

    private static string? SafeRead(RawError raw)
    {
        try { return raw.ReadAsString(); }
        catch (Exception) { return null; }
    }

    private static string? Truncate(string? value) =>
        value is { Length: > 500 } ? value[..500] + "…" : value;

    // ---------------------------------------------------------------- mapping

    private static int RequireId(int? id, string what) =>
        id ?? throw new SubscriptionBillingException(BillingFailureKind.ProviderUnavailable,
            $"The billing provider returned a {what} without an id.");

    /// <summary>States that still hold the shopper on a plan; a repeat subscribe returns such a subscription.</summary>
    internal static bool IsHeld(SubscriptionState? state) =>
        state is not null
        && state != SubscriptionState.Canceled
        && state != SubscriptionState.Expired
        && state != SubscriptionState.FailedToCreate;

    internal static bool IsActive(SubscriptionState? state) =>
        state == SubscriptionState.Active || state == SubscriptionState.Trialing;

    private static bool IsSwitchable(SubscriptionState? state) => IsActive(state);

    private static bool IsOnPlan(Subscription? subscription, string planHandle) =>
        subscription?.Product?.Handle == planHandle && string.IsNullOrEmpty(subscription.NextProductHandle);

    private static string StateName(SubscriptionState? state) => state?.Value ?? "unknown";

    internal static CustomerSubscription Map(Subscription s)
    {
        var held = IsHeld(s.State);
        return new CustomerSubscription(
            Id: RequireId(s.Id, "subscription"),
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            State: StateName(s.State),
            IsActive: IsActive(s.State),
            NextBillingAt: held ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CanceledAt: s.CanceledAt,
            PendingPlanHandle: string.IsNullOrEmpty(s.NextProductHandle) ? null : s.NextProductHandle);
    }

    /// <summary>Maxio requires first and last names; eShop users have only an e-mail, so derive them from it.</summary>
    internal static (string First, string Last) NamesFromEmail(string email)
    {
        var local = (email ?? string.Empty).Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string v) => v.Length == 0 ? v : char.ToUpperInvariant(v[0]) + v[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "eShop";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1).Select(Cap)) : "Shopper";
        return (first, last);
    }
}
