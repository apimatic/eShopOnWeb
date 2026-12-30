using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CustomersRequests = MaxioAdvancedBilling.Requests.Customers;
using FamiliesRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using Sdk = MaxioAdvancedBilling.Models;
using StatusRequests = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using SubscriptionsRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio Advanced Billing SDK. Every call runs under a total budget
/// (<see cref="Bounded{T}"/>), every SDK failure is translated into a <see cref="BillingProviderException"/>
/// in one place, and every write is settled against Maxio's own record through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PlansPerPage = 200;   // the provider's maximum page size
    private const int MaxPlanPages = 10;    // backstop: never walk more than 2,000 products
    private static readonly TimeSpan ReFindTimeout = TimeSpan.FromSeconds(15);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly SiteCollectionMethodCache _collectionMethods;
    private readonly IShopperDirectory _shoppers;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        SiteCollectionMethodCache collectionMethods,
        IShopperDirectory shoppers,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _collectionMethods = collectionMethods;
        _shoppers = shoppers;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted) =>
        Bounded(_settings.ReadBudgetSeconds, requestAborted, LoadPlansAsync);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle)
    {
        var handle = RequireHandle(planHandle);

        // A write runs on its budget alone: a shopper who hangs up must not cut a write Maxio may be carrying out.
        return Bounded(_settings.WriteBudgetSeconds, CancellationToken.None, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(handle, ct);
            var shopper = await _shoppers.ResolveAsync(userName);
            var customer = await EnsureCustomerAsync(shopper, ct);
            var customerId = customer.Id ?? throw Unreadable("CreateCustomer");
            var collectionMethod = await _collectionMethods.GetOrLoadAsync(ReadSiteCollectionMethodAsync, ct);

            var knownSubscriptions = 0;
            var result = await _converge.Once<Sdk.Subscription>(
                $"subscribe:{shopper.CustomerReference}:{plan.Handle}",
                find: async c =>
                {
                    var subscriptions = await ListCustomerSubscriptionsAsync(customerId, c);
                    knownSubscriptions = Math.Max(knownSubscriptions, subscriptions.Count);
                    return subscriptions
                        .Where(s => !IsEndOfLife(s) && HandleEquals(s.Product?.Handle, plan.Handle))
                        .OrderByDescending(s => s.Id)
                        .FirstOrDefault();
                },
                // The reference names the intent: this shopper, this plan, as their (n+1)th subscription. Two racing
                // requests compute the same value; a later re-subscribe (after cancelling) computes a new one.
                write: c => CreateSubscriptionAsync(customerId, plan.Handle,
                    $"{shopper.CustomerReference}:{plan.Handle}:{knownSubscriptions}", collectionMethod, c),
                ReFindTimeout,
                ct);

            LogConverge("subscribe", result.Outcome, result.Value.Id, customerId);
            return new SubscribeResult(ToDetails(result.Value), result.Outcome == ConvergeOutcome.Written);
        });
    }

    public Task<IReadOnlyList<SubscriptionDetails>> ListMySubscriptionsAsync(string userName, CancellationToken requestAborted) =>
        Bounded<IReadOnlyList<SubscriptionDetails>>(_settings.ReadBudgetSeconds, requestAborted, async ct =>
        {
            // A read never creates a customer: no customer yet simply means no subscriptions.
            var customer = await FindCustomerAsync(_shoppers.CustomerReferenceFor(userName), ct);
            if (customer?.Id is not { } customerId)
            {
                return Array.Empty<SubscriptionDetails>();
            }

            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
            return subscriptions.OrderByDescending(s => s.Id).Select(ToDetails).ToList();
        });

    public Task<SubscriptionDetails> SwitchPlanAsync(string userName, int subscriptionId, string planHandle)
    {
        var handle = RequireHandle(planHandle);

        return Bounded(_settings.WriteBudgetSeconds, CancellationToken.None, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(handle, ct);
            await RequireOwnedSubscriptionAsync(userName, subscriptionId, ct);

            var result = await _converge.Once<Sdk.Subscription>(
                $"subscription:{subscriptionId}",
                find: async c =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, c);
                    if (IsOnPlan(current, plan.Handle)) return current;
                    if (IsEndOfLife(current))
                    {
                        throw new SubscriptionStateConflictException(
                            $"Subscription {subscriptionId} is {current.State} and can no longer change plans.");
                    }

                    return null;
                },
                write: async c =>
                {
                    var updated = await ChangeProductAsync(subscriptionId, plan.Handle, c);
                    return IsOnPlan(updated, plan.Handle) ? updated : throw Unreadable("UpdateSubscription");
                },
                ReFindTimeout,
                ct);

            LogConverge("switch", result.Outcome, subscriptionId, null);
            return ToDetails(result.Value);
        });
    }

    public Task<SubscriptionDetails> CancelAsync(string userName, int subscriptionId) =>
        Bounded(_settings.WriteBudgetSeconds, CancellationToken.None, async ct =>
        {
            await RequireOwnedSubscriptionAsync(userName, subscriptionId, ct);

            var result = await _converge.Once<Sdk.Subscription>(
                $"subscription:{subscriptionId}",
                find: async c =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, c);
                    if (current.State == SubscriptionState.Canceled) return current;
                    if (IsEndOfLife(current))
                    {
                        throw new SubscriptionStateConflictException(
                            $"Subscription {subscriptionId} has already ended ({current.State}).");
                    }

                    return null;
                },
                write: async c =>
                {
                    var canceled = await CancelSubscriptionAsync(subscriptionId, c);
                    return canceled.State == SubscriptionState.Canceled ? canceled : throw Unreadable("CancelSubscription");
                },
                ReFindTimeout,
                ct);

            LogConverge("cancel", result.Outcome, subscriptionId, null);
            return ToDetails(result.Value);
        });

    // ---------------------------------------------------------------- plans

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            var currentPage = page;
            var items = await Call("ListProductsForProductFamily",
                () => _client.ProductFamilies.ListProductsForProductFamily(
                    new FamiliesRequests.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = currentPage,
                        PerPage = PlansPerPage,
                    },
                    cancellationToken: ct),
                ex => ex is ApiException<ListProductsForProductFamilyError> e
                    ? e.Error.Match<Exception?>(
                        onString: _ => new BillingProviderException(BillingFailureKind.Configuration, HttpStatusCode.BadGateway,
                            "The configured subscription product family was not found at the billing provider.", e.StatusCode, inner: e),
                        otherwise: _ => null)
                    : null);

            foreach (var product in items.Select(i => i?.Product))
            {
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(product.Handle, product.Name ?? product.Handle, product.Description,
                    product.PriceInCents, product.Interval, product.IntervalUnit?.Value));
            }

            if (items.Count < PlansPerPage)
            {
                break;
            }

            if (page >= MaxPlanPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan list truncated at {Pages} pages of {PerPage}", MaxPlanPages, PlansPerPage);
                break;
            }
        }

        return new PlanCatalog(plans, truncated);
    }

    /// <summary>A handle a caller supplies must be one the configured family offers.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await LoadPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => HandleEquals(p.Handle, handle));
        if (plan is not null) return plan;

        if (catalog.Truncated)
        {
            throw new BillingProviderException(BillingFailureKind.Faulted, HttpStatusCode.ServiceUnavailable,
                "The plan list is too large to verify this plan right now.");
        }

        throw new UnknownPlanException(handle);
    }

    // ---------------------------------------------------------------- customers

    private async Task<Sdk.Customer> EnsureCustomerAsync(Shopper shopper, CancellationToken ct)
    {
        var result = await _converge.Once<Sdk.Customer>(
            $"customer:{shopper.CustomerReference}",
            find: c => FindCustomerAsync(shopper.CustomerReference, c),
            write: c => CreateCustomerAsync(shopper, c),
            ReFindTimeout,
            ct);

        LogConverge("customer", result.Outcome, null, result.Value.Id);
        return result.Value;
    }

    private async Task<Sdk.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new CustomersRequests.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            // A match must carry the key we asked for.
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.Ordinal) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference
        }
        catch (SdkException ex)
        {
            throw Fail("ReadCustomerByReference", ex, null);
        }
    }

    private async Task<Sdk.Customer> CreateCustomerAsync(Shopper shopper, CancellationToken ct)
    {
        var response = await Call("CreateCustomer",
            () => _client.Customers.CreateCustomer(
                new CustomersRequests.CreateCustomerOperationRequest
                {
                    Body = new Sdk.CreateCustomerRequest
                    {
                        Customer = new Sdk.CreateCustomer
                        {
                            FirstName = shopper.FirstName,
                            LastName = shopper.LastName,
                            Email = shopper.Email,
                            Reference = shopper.CustomerReference,
                        },
                    },
                },
                cancellationToken: ct),
            ex => ex is ApiException<CreateCustomerError> e
                ? e.Error.Match<Exception?>(
                    onCustomerErrorResponseModel: m => FromStatus(e.StatusCode, CustomerErrors(m), e),
                    otherwise: _ => null)
                : null);

        return response.Customer;
    }

    private static IReadOnlyList<string>? CustomerErrors(Sdk.CustomerErrorResponseModel model) =>
        model.Errors?.Match<IReadOnlyList<string>?>(
            onCustomerError: e => e.Customer is null ? null : new[] { e.Customer },
            onListOfString: list => list,
            otherwise: _ => null);

    // ---------------------------------------------------------------- subscriptions

    private async Task<IReadOnlyList<Sdk.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await Call("ListCustomerSubscriptions",
            () => _client.Customers.ListCustomerSubscriptions(
                new CustomersRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct));

        return items
            .Select(i => i?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => s!)
            .ToList();
    }

    /// <summary>The subscription id must be one Maxio lists for the caller's own customer.</summary>
    private async Task<Sdk.Subscription> RequireOwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(_shoppers.CustomerReferenceFor(userName), ct);
        if (customer?.Id is not { } customerId)
        {
            throw new SubscriptionNotFoundException(subscriptionId);
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
        return subscriptions.FirstOrDefault(s => s.Id == subscriptionId)
               ?? throw new SubscriptionNotFoundException(subscriptionId);
    }

    private async Task<Sdk.Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Call("ReadSubscription",
            () => _client.Subscriptions.ReadSubscription(
                new SubscriptionsRequests.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct));

        return response.Subscription ?? throw Unreadable("ReadSubscription");
    }

    /// <summary>
    /// Shoppers subscribe without card capture, so collection must be invoice-based: <c>remittance</c> on
    /// Relationship Invoicing sites, <c>invoice</c> on (legacy) statement-based sites. Never <c>automatic</c>,
    /// which Maxio refuses when no payment method is on file.
    /// </summary>
    private async Task<CollectionMethod> ReadSiteCollectionMethodAsync(CancellationToken ct)
    {
        var response = await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
        var site = response.Site;

        var relationshipInvoicing = site.RelationshipInvoicingEnabled
            // Undocumented/nullable flag: fall back to fields that only Relationship Invoicing sites return.
            ?? (site.CustomerHierarchyEnabled is not null || site.WhopaysEnabled is not null
                || site.WhopaysDefaultPayer is not null || site.MultiFrequencyEnabled is not null);

        var method = relationshipInvoicing ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _logger.LogInformation("Maxio site uses {Architecture}; subscriptions collect by {CollectionMethod}",
            relationshipInvoicing ? "Relationship Invoicing" : "statements", method.Value);
        return method;
    }

    private async Task<Sdk.Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await Call("CreateSubscription",
            () => _client.Subscriptions.CreateSubscription(
                new SubscriptionsRequests.CreateSubscriptionOperationRequest
                {
                    Body = new Sdk.CreateSubscriptionRequest
                    {
                        Subscription = new Sdk.CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                cancellationToken: ct),
            ex => ex is ApiException<CreateSubscriptionError> e
                ? e.Error.Match<Exception?>(
                    onErrorListResponseModel: m => FromStatus(e.StatusCode, m.Errors, e),
                    otherwise: _ => null)
                : null);

        return response.Subscription ?? throw Unreadable("CreateSubscription");
    }

    /// <summary>Immediate product change (no <c>product_change_delayed</c>): the subscription is on the new plan at once.</summary>
    private async Task<Sdk.Subscription> ChangeProductAsync(int subscriptionId, string planHandle, CancellationToken ct)
    {
        var response = await Call("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(
                new SubscriptionsRequests.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new Sdk.UpdateSubscriptionRequest
                    {
                        Subscription = new Sdk.UpdateSubscription { ProductHandle = planHandle },
                    },
                },
                cancellationToken: ct),
            ex => ex is ApiException<UpdateSubscriptionError> e
                ? e.Error.Match<Exception?>(
                    onErrorListResponseModel: m => FromStatus(e.StatusCode, m.Errors, e),
                    otherwise: _ => null)
                : null);

        return response.Subscription ?? throw Unreadable("UpdateSubscription");
    }

    /// <summary>Immediate cancellation: no schedule parameters are sent.</summary>
    private async Task<Sdk.Subscription> CancelSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Call("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(
                new StatusRequests.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct),
            ex => ex is ApiException<CancelSubscriptionError> e
                ? e.Error.Match<Exception?>(
                    onCancelSubscriptionErrorResponse: body => FromStatus(e.StatusCode,
                        body.Match<IReadOnlyList<string>?>(
                            onErrorListResponseModel: m => m.Errors,
                            onSingleErrorResponseModel: m => new[] { m.Error },
                            otherwise: _ => null),
                        e),
                    onNoContent: _ => new SubscriptionNotFoundException(subscriptionId),
                    otherwise: _ => null)
                : null);

        return response.Subscription ?? throw Unreadable("CancelSubscription");
    }

    // ---------------------------------------------------------------- mapping

    private static SubscriptionDetails ToDetails(Sdk.Subscription s)
    {
        var ended = IsEndOfLife(s);
        return new SubscriptionDetails(
            SubscriptionId: s.Id ?? 0,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            State: s.State?.Value,
            IsActive: s.State == SubscriptionState.Active,
            NextBillingAt: ended ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CanceledAt: s.CanceledAt);
    }

    private static bool IsEndOfLife(Sdk.Subscription s) =>
        s.State == SubscriptionState.Canceled
        || s.State == SubscriptionState.Expired
        || s.State == SubscriptionState.FailedToCreate
        || s.State == SubscriptionState.OnHold
        || s.State == SubscriptionState.Suspended
        || s.State == SubscriptionState.TrialEnded;

    private static bool IsOnPlan(Sdk.Subscription s, string planHandle) =>
        HandleEquals(s.Product?.Handle, planHandle) && string.IsNullOrEmpty(s.NextProductHandle);

    private static bool HandleEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string RequireHandle(string? planHandle) =>
        string.IsNullOrWhiteSpace(planHandle)
            ? throw new InvalidBillingRequestException("planHandle is required.")
            : planHandle.Trim();

    // ---------------------------------------------------------------- budget & error boundary

    /// <summary>
    /// The one home of the total time bound. Reads link the caller's abort token; writes pass
    /// <see cref="CancellationToken.None"/> so only the budget can cut them.
    /// </summary>
    private async Task<T> Bounded<T>(int budgetSeconds, CancellationToken callerToken, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(TimeSpan.FromSeconds(budgetSeconds));
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio work exceeded its {Budget}s budget", budgetSeconds);
            throw new BillingProviderException(BillingFailureKind.Unavailable, HttpStatusCode.GatewayTimeout,
                "The billing provider did not answer in time. It is safe to retry the request.", inner: ex);
        }
    }

    /// <summary>Runs one SDK call, translating any SDK failure. <paramref name="typed"/> reads the operation's typed error body.</summary>
    private async Task<T> Call<T>(string operation, Func<Task<T>> call, Func<SdkException, Exception?>? typed = null)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Fail(operation, ex, typed);
        }
    }

    private Exception Fail(string operation, SdkException ex, Func<SdkException, Exception?>? typed)
    {
        var mapped = typed?.Invoke(ex) ?? Translate(ex);

        if (mapped is BillingProviderException { Kind: BillingFailureKind.Rejected } rejected)
        {
            _logger.LogWarning("Maxio {Operation} rejected with {ProviderStatus}: {Errors}",
                operation, (int?)rejected.ProviderStatus, string.Join("; ", rejected.Errors));
        }
        else if (mapped is BillingProviderException provider)
        {
            _logger.LogError(ex, "Maxio {Operation} failed ({Kind}, provider status {ProviderStatus})",
                operation, provider.Kind, (int?)provider.ProviderStatus);
        }

        return mapped;
    }

    private static Exception Translate(SdkException ex) => ex switch
    {
        ApiException<RawError> api => FromStatus(api.StatusCode, ErrorsFromBody(api.Error), api),
        // A 2xx we could not read: the call may have succeeded. A non-2xx: the provider refused, only the detail was lost.
        ResponseDeserializationException bad when (int)bad.StatusCode is >= 200 and < 300 =>
            new BillingProviderException(BillingFailureKind.Faulted, HttpStatusCode.BadGateway,
                "The billing provider returned a response that could not be processed.", bad.StatusCode, inner: bad),
        ApiException api => FromStatus(api.StatusCode, null, api),
        SdkTimeoutException timeout => new BillingProviderException(BillingFailureKind.Unavailable, HttpStatusCode.GatewayTimeout,
            "The billing provider did not answer in time. It is safe to retry the request.", inner: timeout),
        SdkConnectionException connection => new BillingProviderException(BillingFailureKind.Unavailable, HttpStatusCode.BadGateway,
            "The billing provider could not be reached. It is safe to retry the request.", inner: connection),
        AuthSchemeException auth => new BillingProviderException(BillingFailureKind.Configuration, HttpStatusCode.BadGateway,
            "The billing provider is unavailable.", inner: auth),
        _ => new BillingProviderException(BillingFailureKind.Faulted, HttpStatusCode.BadGateway,
            "The billing provider failed to process the request.", inner: ex),
    };

    private static BillingProviderException FromStatus(HttpStatusCode providerStatus, IReadOnlyList<string>? errors, Exception inner)
    {
        var status = (int)providerStatus;
        return status switch
        {
            // Our credentials, not the shopper's.
            401 or 403 => new BillingProviderException(BillingFailureKind.Configuration, HttpStatusCode.BadGateway,
                "The billing provider is unavailable.", providerStatus, inner: inner),
            // Our quota, not the shopper's.
            429 => new BillingProviderException(BillingFailureKind.Configuration, HttpStatusCode.ServiceUnavailable,
                "The billing provider is busy. Please retry shortly.", providerStatus, inner: inner),
            404 => new BillingProviderException(BillingFailureKind.Rejected, HttpStatusCode.NotFound,
                "The requested billing record was not found.", providerStatus, errors, inner),
            >= 400 and < 500 => new BillingProviderException(BillingFailureKind.Rejected, providerStatus,
                "The billing provider rejected the request.", providerStatus, errors, inner),
            _ => new BillingProviderException(BillingFailureKind.Faulted, HttpStatusCode.BadGateway,
                "The billing provider failed to process the request.", providerStatus, inner: inner),
        };
    }

    /// <summary>Best-effort read of Maxio's <c>errors</c>/<c>error</c> body from an untyped error; never throws.</summary>
    private static IReadOnlyList<string>? ErrorsFromBody(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.String) return new[] { errors.GetString()! };
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                return new[] { error.GetString()! };
            }
        }
        catch (Exception)
        {
            // Not JSON (a gateway page, plain text): no detail to surface.
        }

        return null;
    }

    private BillingProviderException Unreadable(string operation)
    {
        _logger.LogError("Maxio {Operation} returned success without the expected record", operation);
        return new BillingProviderException(BillingFailureKind.Faulted, HttpStatusCode.BadGateway,
            "The billing provider returned an incomplete response.");
    }

    private void LogConverge(string write, ConvergeOutcome outcome, int? subscriptionId, int? customerId) =>
        _logger.LogInformation("Maxio {Write}: {Outcome} (subscription {SubscriptionId}, customer {CustomerId})",
            write, outcome, subscriptionId, customerId);
}
