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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioModels = MaxioAdvancedBilling.Models;
using MaxioRequests = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing (the billing system of record).
/// No local state: the shopper ↔ customer ↔ subscription link lives in Maxio as <c>reference</c> values,
/// so repeats are settled against Maxio and nothing is lost when the app restarts.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Maxio's maximum page size for product listings.</summary>
    internal const int ProductPageSize = 200;

    private const string ReferencePrefix = "eshop";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly SiteCollectionMethod _collectionMethod;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        SiteCollectionMethod collectionMethod,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _collectionMethod = collectionMethod;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The Maxio customer reference for a shopper. Deterministic, so every request for the same shopper converges on one customer.</summary>
    public static string CustomerReference(string userKey) =>
        $"{ReferencePrefix}:{userKey.Trim().ToLowerInvariant()}";

    /// <summary>The Maxio subscription reference for a shopper + plan: one subscription per shopper per plan.</summary>
    public static string SubscriptionReference(string userKey, string planHandle) =>
        $"{CustomerReference(userKey)}:{planHandle}";

    public Task<OfferedPlans> GetOfferedPlansAsync(CancellationToken cancellationToken) =>
        RunAsync("list plans", ReadBudget(cancellationToken), ListOfferedPlansAsync);

    public Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken) =>
        RunAsync("list subscriptions", ReadBudget(cancellationToken), async ct =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userKey), ct);
            if (customer?.Id is not int customerId)
                return (IReadOnlyList<SubscriptionSummary>)Array.Empty<SubscriptionSummary>();

            var responses = await _client.Customers.ListCustomerSubscriptions(
                new MaxioRequests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);

            return responses
                .Select(r => r?.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => ToSummary(s!))
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        });

    public Task<SubscribeOutcome> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken)
    {
        // A write runs on its own budget, not on the caller's abort token: a shopper hanging up must not cut
        // a write Maxio may already be carrying out. Their retry then finds the record.
        _ = cancellationToken;
        return RunAsync("subscribe", WriteBudget(), async ct =>
        {
            // Cross-operation invariant: only a plan the store offers (the same set GET /api/subscription-plans
            // serves) may be subscribed to. Checked before any Maxio write.
            var offered = await ListOfferedPlansAsync(ct);
            var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw new BillingException(BillingFailureKind.PlanNotOffered,
                    $"'{planHandle}' is not an available subscription plan.");
            }

            // The store captures no payment method, so the subscription is invoice-billed with the method the
            // site's architecture allows. Resolved before anything is written: an unknown architecture creates nothing.
            var collectionMethod = await _collectionMethod.GetAsync(ct);

            var customer = await EnsureCustomerAsync(shopper, ct);
            var customerId = customer.Id!.Value;

            var reference = SubscriptionReference(shopper.UserKey, plan.Handle);
            var (subscription, created) = await _converge.OnceAsync(
                "subscription:" + reference,
                findCt => FindSubscriptionAsync(reference, findCt),
                async writeCt =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new MaxioRequests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new MaxioModels.CreateSubscriptionRequest
                            {
                                Subscription = new MaxioModels.CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    Reference = reference,
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        },
                        cancellationToken: writeCt);
                    return response.Subscription
                        ?? throw new BillingException(BillingFailureKind.OutcomeUnknown,
                            "The billing provider accepted the subscription but returned no details. Repeat the request to confirm it.");
                },
                ct);

            if (subscription.Id is null)
            {
                throw new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider returned a subscription without an id. Repeat the request to confirm it.");
            }

            _logger.LogInformation(
                "Subscription {SubscriptionId} for Maxio customer {CustomerId} on plan {PlanHandle} {Outcome} (state {State}).",
                subscription.Id, customerId, plan.Handle, created ? "created" : "already existed", subscription.State?.Value);

            return new SubscribeOutcome(ToSummary(subscription, plan), created);
        });
    }

    /// <summary>
    /// The one member that defines which plans are offered. Both the plan listing and the subscribe
    /// validation use it, so they can never disagree.
    /// </summary>
    private async Task<OfferedPlans> ListOfferedPlansAsync(CancellationToken ct)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > _settings.MaxPlanPages)
            {
                // The cap stopped us before Maxio signalled the end: the result is partial, and says so.
                truncated = true;
                _logger.LogWarning("Plan listing stopped at the {MaxPages}-page cap; the plan list is partial.", _settings.MaxPlanPages);
                break;
            }

            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioRequests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = page,
                    PerPage = ProductPageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(p => p?.Product))
            {
                if (ToPlan(product) is { } plan)
                    plans.Add(plan);
            }

            if (products.Count < ProductPageSize)
                break;
        }

        return new OfferedPlans(plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList(), truncated);
    }

    private static SubscriptionPlan? ToPlan(MaxioModels.Product? product)
    {
        if (product is null
            || string.IsNullOrWhiteSpace(product.Handle)
            || product.ArchivedAt is not null
            || product.PriceInCents is null)
        {
            return null;
        }

        return new SubscriptionPlan(
            product.Handle,
            string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
            product.PriceInCents.Value,
            product.Interval,
            product.IntervalUnit?.Value);
    }

    private async Task<MaxioModels.Customer> EnsureCustomerAsync(BillingShopper shopper, CancellationToken ct)
    {
        var reference = CustomerReference(shopper.UserKey);
        var (customer, created) = await _converge.OnceAsync(
            "customer:" + reference,
            findCt => FindCustomerAsync(reference, findCt),
            async writeCt =>
            {
                var response = await _client.Customers.CreateCustomer(
                    new MaxioRequests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new MaxioModels.CreateCustomerRequest
                        {
                            Customer = new MaxioModels.CreateCustomer
                            {
                                FirstName = shopper.FirstName,
                                LastName = shopper.LastName,
                                Email = shopper.Email,
                                Reference = reference,
                            },
                        },
                    },
                    cancellationToken: writeCt);
                return response.Customer;
            },
            ct);

        if (customer.Id is null)
        {
            throw new BillingException(BillingFailureKind.OutcomeUnknown,
                "The billing provider returned a customer without an id. Repeat the request to confirm it.");
        }

        if (created)
            _logger.LogInformation("Created Maxio customer {CustomerId} for a shopper.", customer.Id);

        return customer;
    }

    /// <summary>Customer by reference, or null when Maxio holds none. A match must carry the reference we asked for.</summary>
    private async Task<MaxioModels.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioRequests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.Ordinal) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Subscription by reference, or null when Maxio holds none. A match must carry the reference we asked for.</summary>
    private async Task<MaxioModels.Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioRequests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            var subscription = response.Subscription;
            return subscription is not null && string.Equals(subscription.Reference, reference, StringComparison.Ordinal)
                ? subscription
                : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private static SubscriptionSummary ToSummary(MaxioModels.Subscription s, SubscriptionPlan? plan = null) => new(
        SubscriptionId: s.Id!.Value,
        PlanHandle: s.Product?.Handle ?? plan?.Handle,
        PlanName: s.Product?.Name ?? plan?.Name,
        PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents ?? plan?.PriceInCents,
        Currency: s.Currency,
        Interval: s.Product?.Interval ?? plan?.Interval,
        IntervalUnit: s.Product?.IntervalUnit?.Value ?? plan?.IntervalUnit,
        State: s.State?.Value ?? "unknown",
        // current_period_ends_at is "when the next regularly scheduled attempted charge will occur";
        // next_assessment_at diverges only while a renewal payment is being retried.
        NextBillingDate: s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
        CurrentPeriodStartedAt: s.CurrentPeriodStartedAt,
        ActivatedAt: s.ActivatedAt,
        CreatedAt: s.CreatedAt);

    private CancellationTokenSource ReadBudget(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(_settings.ReadBudget);
        return cts;
    }

    private CancellationTokenSource WriteBudget() => new(_settings.WriteBudget);

    /// <summary>
    /// The integration boundary: every Maxio call runs under one total budget and every SDK failure is
    /// translated into a caller-safe <see cref="BillingException"/> here, in one ladder.
    /// </summary>
    private async Task<T> RunAsync<T>(string operation, CancellationTokenSource budget, Func<CancellationToken, Task<T>> work)
    {
        using (budget)
        {
            try
            {
                return await work(budget.Token);
            }
            catch (BillingException)
            {
                throw;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                // Our budget expired (or the caller of a read hung up). For a write the outcome may be unknown.
                _logger.LogWarning("Maxio {Operation} exceeded its time budget.", operation);
                throw new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not answer in time. Repeating the same request is safe.");
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                throw ex.Error.Match(
                    onCustomerErrorResponse1: body => Rejected(operation, ex, CustomerErrors(body)),
                    otherwise: _ => FromStatus(operation, ex));
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw ex.Error.Match(
                    onErrorListResponse1: body => Rejected(operation, ex, body.Errors),
                    otherwise: _ => FromStatus(operation, ex));
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: _ =>
                    {
                        // 404: the configured product family does not exist on this site — our misconfiguration.
                        _logger.LogError("Maxio product family '{Family}' was not found (HTTP {Status}). Check Maxio:ProductFamilyHandle.",
                            _settings.ProductFamilyHandle, (int)ex.StatusCode);
                        return new BillingException(BillingFailureKind.Unavailable,
                            "Subscription plans are temporarily unavailable.", providerStatus: (int)ex.StatusCode, innerException: ex);
                    },
                    otherwise: _ => FromStatus(operation, ex));
            }
            catch (ApiException<FindSubscriptionError> ex)
            {
                throw ex.Error.Match(
                    onNoContent: _ => FromStatus(operation, ex),
                    otherwise: _ => FromStatus(operation, ex));
            }
            catch (ApiException<RawError> ex)
            {
                throw FromStatus(operation, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogWarning(ex, "Maxio {Operation}: response (HTTP {Status}) did not match {TargetType}.",
                    operation, (int)ex.StatusCode, ex.TargetType?.Name);
                // An unreadable success body is an unknown outcome; an unreadable error body is still a refusal.
                var success = (int)ex.StatusCode is >= 200 and < 300;
                throw new BillingException(success ? BillingFailureKind.OutcomeUnknown : StatusKind((int)ex.StatusCode),
                    "The billing provider returned a response that could not be processed.",
                    providerStatus: (int)ex.StatusCode, innerException: ex);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning(ex, "Maxio {Operation} timed out after {Timeout}.", operation, ex.Timeout);
                throw new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider did not answer in time. Repeating the same request is safe.", innerException: ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Maxio {Operation}: provider unreachable.", operation);
                throw new BillingException(BillingFailureKind.OutcomeUnknown,
                    "The billing provider could not be reached. Repeating the same request is safe.", innerException: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applicable.", operation);
                throw new BillingException(BillingFailureKind.Unavailable,
                    "Billing is temporarily unavailable.", innerException: ex);
            }
        }
    }

    private BillingException Rejected(string operation, ApiException ex, IReadOnlyList<string> details)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Operation} refused (HTTP {Status}): {Errors}", operation, status, string.Join("; ", details));
        var kind = StatusKind(status);
        return kind == BillingFailureKind.Rejected
            ? new BillingException(kind, "The billing provider rejected the request.", details, status, ex)
            : new BillingException(kind, "Billing is temporarily unavailable.", providerStatus: status, innerException: ex);
    }

    private BillingException FromStatus(string operation, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var kind = StatusKind(status);
        if (kind == BillingFailureKind.Rejected)
            _logger.LogWarning("Maxio {Operation} refused (HTTP {Status}).", operation, status);
        else
            _logger.LogError("Maxio {Operation} failed (HTTP {Status}).", operation, status);

        return kind == BillingFailureKind.Rejected
            ? new BillingException(kind, "The billing provider rejected the request.", providerStatus: status, innerException: ex)
            : new BillingException(kind, "Billing is temporarily unavailable.", providerStatus: status, innerException: ex);
    }

    /// <summary>
    /// 401/403 mean OUR credentials are wrong and 429 means OUR quota is spent — not the caller's fault.
    /// 404 here means a resource we addressed (family, customer) is missing: also ours. Other 4xx are refusals
    /// of the caller's request; everything else is the provider failing.
    /// </summary>
    private static BillingFailureKind StatusKind(int status) => status switch
    {
        401 or 403 or 404 or 429 => BillingFailureKind.Unavailable,
        >= 400 and < 500 => BillingFailureKind.Rejected,
        _ => BillingFailureKind.Unavailable,
    };

    private static IReadOnlyList<string> CustomerErrors(MaxioModels.CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
            return Array.Empty<string>();

        return body.Errors.Match(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
            onListOfString: list => list,
            otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
    }
}
