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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing (the billing system of record).
/// Contract facts are taken from <c>maxio-advanced-billing-plan.md</c> (rows C1–C8).
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Largest page Maxio accepts on the list operations in scope.</summary>
    internal const int PageSize = 200;

    /// <summary>Hard page cap on every list walk, independent of the provider's cooperation.</summary>
    internal const int MaxPages = 10;

    internal const string CustomerReferencePrefix = "eshop:";

    private const string PlanCacheKey = "maxio:plan-catalog";

    // The site's invoicing architecture does not change at runtime: read it once per process.
    private readonly SemaphoreSlim _collectionMethodGate = new(1, 1);
    private CollectionMethod? _collectionMethod;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Converge converge,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = new Budget(_settings.CallBudget, cancellationToken);
        return await Guard("list plans", budget, () => GetCatalogAsync(budget.Read, bypassCache: true));
    }

    private async Task<PlanCatalog> GetCatalogAsync(CancellationToken ct, bool bypassCache = false)
    {
        if (!bypassCache && _cache.TryGetValue(PlanCacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> rows;
            try
            {
                rows = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle!.Trim(),
                        Page = page,
                        PerPage = PageSize,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The configured family does not exist on this site: a deployment fault, not the caller's.
                _logger.LogError("Maxio product family configured in Maxio:ProductFamilyHandle was not found on the site.");
                throw new SubscriptionBillingException(BillingFailureKind.Unavailable,
                    "The subscription catalog is not available right now.", ex);
            }

            foreach (var product in rows.Select(r => r.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (rows.Count < PageSize)
            {
                break;
            }

            if (page >= MaxPages)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan catalog exceeded {MaxPages} pages of {PageSize}; the catalog is truncated.", MaxPages, PageSize);
                break;
            }
        }

        var catalog = new PlanCatalog(plans, truncated);
        _cache.Set(PlanCacheKey, catalog, _settings.PlanCacheDuration);
        return catalog;
    }

    /// <summary>Invariant: a plan handle supplied by a caller must be one the configured family offers.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
        }

        var handle = planHandle.Trim();
        var plan = (await GetCatalogAsync(ct)).Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is null)
        {
            // The cache may be stale: re-read once before refusing.
            var fresh = await GetCatalogAsync(ct, bypassCache: true);
            plan = fresh.Plans.FirstOrDefault(p => p.Handle == handle);
            if (plan is null)
            {
                throw fresh.Truncated
                    ? new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                        "The plan could not be verified right now. Please try again later.")
                    : new SubscriptionBillingException(BillingFailureKind.InvalidRequest,
                        $"'{handle}' is not an available subscription plan.");
            }
        }

        return plan;
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<BillingSubscription> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = new Budget(_settings.CallBudget, cancellationToken);
        return await Guard("subscribe", budget, async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, budget.Read);

            // Writes run on the budget alone: a caller hanging up must not cut a write Maxio may already be doing.
            var collectionMethod = await GetInvoiceCollectionMethodAsync(budget.Read);
            var customerId = await EnsureCustomerAsync(subscriber, budget.Write);

            var subscription = await _converge.OnceAsync(
                $"subscribe:{subscriber.CustomerReference}:{plan.Handle}",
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
                                    // No payment method is ever captured by this app: the shopper is invoiced.
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        },
                        cancellationToken: ct);
                    var created = response.Subscription ?? throw new UnknownOutcomeException("CreateSubscription returned no subscription.");
                    _logger.LogInformation("Maxio subscription {SubscriptionId} created for customer {CustomerId} on plan {PlanHandle} (state {State}).",
                        created.Id, customerId, plan.Handle, created.State?.Value);
                    return created;
                },
                isAmbiguous: IsAmbiguousWriteFailure,
                budget.Write);

            return Map(subscription);
        });
    }

    /// <summary>
    /// Invoice-style collection valid for the site's architecture (business rules createSubscription.1/.6/.40):
    /// <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites.
    /// Automatic collection would charge the signup balance at once and is refused when no payment method is on file.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is { } known)
        {
            return known;
        }

        await _collectionMethodGate.WaitAsync(ct);
        try
        {
            if (_collectionMethod is null)
            {
                var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
                if (site.RelationshipInvoicingEnabled is null)
                {
                    _logger.LogWarning("Maxio site did not report relationship_invoicing_enabled; assuming statement-based invoicing.");
                }

                _collectionMethod = site.RelationshipInvoicingEnabled == true
                    ? CollectionMethod.Remittance
                    : CollectionMethod.Invoice;
                _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with '{CollectionMethod}' collection.",
                    site.RelationshipInvoicingEnabled == true ? "Relationship Invoicing" : "statement-based invoicing",
                    _collectionMethod.Value);
            }

            return _collectionMethod;
        }
        finally
        {
            _collectionMethodGate.Release();
        }
    }

    private async Task<Subscription?> FindHeldSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
        var matches = subscriptions
            .Where(s => s.Product?.Handle == planHandle && IsHeld(s.State))
            .OrderBy(s => s.Id)
            .ToList();

        if (matches.Count > 1)
        {
            _logger.LogWarning("Maxio customer {CustomerId} holds {Count} live subscriptions to plan {PlanHandle}; returning the oldest.",
                customerId, matches.Count, planHandle);
        }

        if (matches.Count == 0 && truncated)
        {
            // Cannot prove there is no existing subscription: refuse rather than risk a duplicate.
            throw new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                "Your existing subscriptions could not be fully checked. Please try again later.");
        }

        return matches.FirstOrDefault();
    }

    // ---------------------------------------------------------------- customer

    private sealed record CustomerHandle(int Id);

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var customer = await _converge.OnceAsync(
            $"customer:{subscriber.CustomerReference}",
            find: c => FindCustomerAsync(subscriber.CustomerReference, c),
            write: async c =>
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
                                Reference = subscriber.CustomerReference,
                            },
                        },
                    },
                    cancellationToken: c);
                var id = response.Customer.Id ?? throw new UnknownOutcomeException("CreateCustomer returned no customer id.");
                _logger.LogInformation("Maxio customer {CustomerId} created.", id);
                return new CustomerHandle(id);
            },
            isAmbiguous: IsAmbiguousWriteFailure,
            ct);

        return customer.Id;
    }

    private async Task<CustomerHandle?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var customer = response.Customer;
        if (customer.Id is null || !string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
        {
            // A record that does not carry the key we asked for is not a match; never treat it as one.
            throw new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                "Your billing account could not be verified. Please try again later.");
        }

        return new CustomerHandle(customer.Id.Value);
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        using var budget = new Budget(_settings.CallBudget, cancellationToken);
        return await Guard("list subscriptions", budget, async () =>
        {
            // A read never creates a customer: no customer simply means no subscriptions.
            var customer = await FindCustomerAsync(subscriber.CustomerReference, budget.Read);
            if (customer is null)
            {
                return new SubscriptionList(Array.Empty<BillingSubscription>(), false);
            }

            var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customer.Id, budget.Read);
            return new SubscriptionList(subscriptions.OrderBy(s => s.Id).Select(Map).ToList(), truncated);
        });
    }

    private async Task<(List<Subscription> Subscriptions, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var result = new List<Subscription>();
        for (var page = 1; ; page++)
        {
            var rows = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize },
                cancellationToken: ct);

            // Keep only the caller's rows even if the provider-side filter were ignored.
            result.AddRange(rows
                .Select(r => r.Subscription)
                .OfType<Subscription>()
                .Where(s => s.Id is not null && s.Customer?.Id == customerId));

            if (rows.Count < PageSize)
            {
                return (result, false);
            }

            if (page >= MaxPages)
            {
                _logger.LogWarning("Maxio subscription list for customer {CustomerId} exceeded {MaxPages} pages; result truncated.", customerId, MaxPages);
                return (result, true);
            }
        }
    }

    /// <summary>Invariant: a subscription id supplied by a caller must be one of the caller's own subscriptions.</summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(subscriber.CustomerReference, ct)
            ?? throw SubscriptionNotFound(subscriptionId);

        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customer.Id, ct);
        var owned = subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        if (owned is null)
        {
            throw truncated
                ? new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                    "Your subscriptions could not be fully checked. Please try again later.")
                : SubscriptionNotFound(subscriptionId);
        }

        return owned;
    }

    private static SubscriptionBillingException SubscriptionNotFound(int subscriptionId) =>
        new(BillingFailureKind.NotFound, $"Subscription {subscriptionId} was not found.");

    // ---------------------------------------------------------------- switch plan

    public async Task<BillingSubscription> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken)
    {
        using var budget = new Budget(_settings.CallBudget, cancellationToken);
        return await Guard("switch plan", budget, async () =>
        {
            var plan = await RequireOfferedPlanAsync(newPlanHandle, budget.Read);
            var owned = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, budget.Read);

            if (!IsHeld(owned.State))
            {
                throw new SubscriptionBillingException(BillingFailureKind.Conflict,
                    $"Subscription {subscriptionId} is {owned.State?.Value ?? "not active"} and cannot change plan.");
            }

            var switched = await _converge.OnceAsync(
                $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return current.Product?.Handle == plan.Handle ? current : null;
                },
                write: async ct =>
                {
                    var response = await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    ProductChangeDelayed = false,
                                    DeferSignup = null, // send only the product change
                                },
                            },
                        },
                        cancellationToken: ct);

                    var updated = response.Subscription ?? throw new UnknownOutcomeException("UpdateSubscription returned no subscription.");
                    if (updated.Product?.Handle != plan.Handle)
                    {
                        // Not applied immediately (e.g. scheduled for renewal): let the re-find settle it.
                        throw new UnknownOutcomeException("UpdateSubscription did not apply the product change immediately.");
                    }

                    _logger.LogInformation("Maxio subscription {SubscriptionId} switched to plan {PlanHandle}.", subscriptionId, plan.Handle);
                    return updated;
                },
                isAmbiguous: IsAmbiguousWriteFailure,
                budget.Write);

            return Map(switched);
        });
    }

    // ---------------------------------------------------------------- cancel

    public async Task<BillingSubscription> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = new Budget(_settings.CallBudget, cancellationToken);
        return await Guard("cancel", budget, async () =>
        {
            var owned = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, budget.Read);
            if (!IsHeld(owned.State))
            {
                return Map(owned); // already no longer active: the request's intent already holds
            }

            var canceled = await _converge.OnceAsync(
                $"subscription:{subscriptionId}",
                find: async ct =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, ct);
                    return IsHeld(current.State) ? null : current;
                },
                write: async ct =>
                {
                    // No body: an immediate cancellation (never end-of-period / scheduled).
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: ct);
                    var result = response.Subscription ?? throw new UnknownOutcomeException("CancelSubscription returned no subscription.");
                    if (IsHeld(result.State))
                    {
                        throw new UnknownOutcomeException("CancelSubscription returned a subscription that is still live.");
                    }

                    _logger.LogInformation("Maxio subscription {SubscriptionId} canceled (state {State}).", subscriptionId, result.State?.Value);
                    return result;
                },
                isAmbiguous: IsAmbiguousWriteFailure,
                budget.Write);

            return Map(canceled);
        });
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);
        return response.Subscription
            ?? throw new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                "The subscription could not be read. Please try again later.");
    }

    // ---------------------------------------------------------------- mapping

    /// <summary>
    /// "Held" = the subscription is still in force (live or problem states). End-of-life states are not held.
    /// An unknown state counts as held: never create a duplicate, and still attempt a cancel.
    /// </summary>
    internal static bool IsHeld(SubscriptionState? state)
    {
        if (state is null)
        {
            return true;
        }

        return !(state == SubscriptionState.Canceled
                 || state == SubscriptionState.Expired
                 || state == SubscriptionState.FailedToCreate
                 || state == SubscriptionState.OnHold
                 || state == SubscriptionState.Suspended
                 || state == SubscriptionState.TrialEnded);
    }

    private static BillingSubscription Map(Subscription s)
    {
        var held = IsHeld(s.State);
        return new BillingSubscription(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            held,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.Currency,
            held ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            s.CanceledAt,
            string.IsNullOrEmpty(s.NextProductHandle) ? null : s.NextProductHandle);
    }

    // ---------------------------------------------------------------- failure handling

    /// <summary>Thrown when a write's result cannot be read; settled by finding the provider's record again.</summary>
    private sealed class UnknownOutcomeException(string message) : Exception(message);

    /// <summary>
    /// A failure after which Maxio may hold the record anyway: no usable response (transport failure, timeout),
    /// an unreadable response, an empty result, or a 4xx refusal that can mean "exists / taken / already done".
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException => true,
        UnknownOutcomeException => true,
        ApiException api => (int)api.StatusCode is >= 400 and < 500
                            && api.StatusCode is not HttpStatusCode.Unauthorized and not HttpStatusCode.Forbidden,
        _ => false,
    };

    /// <summary>
    /// The single boundary where SDK failures become <see cref="SubscriptionBillingException"/> with a caller-safe
    /// message. Provider detail is logged (never request bodies or credentials).
    /// </summary>
    private async Task<T> Guard<T>(string operation, Budget budget, Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (budget.CallerCanceled)
        {
            throw; // the caller went away; not a provider failure
        }
        catch (OperationCanceledException ex) when (budget.Expired)
        {
            _logger.LogWarning("Maxio {Operation} exceeded the {Budget} call budget.", operation, _settings.CallBudget);
            throw new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                "The billing system did not respond in time. It is safe to retry the request.", ex);
        }
        catch (UnknownOutcomeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: outcome could not be confirmed.", operation);
            throw new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                "The billing change could not be confirmed. It is safe to retry the request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreadable response (HTTP {Status}, target {Type}).",
                operation, (int)ex.StatusCode, ex.TargetType.Name);
            throw (int)ex.StatusCode is >= 200 and < 300
                ? new SubscriptionBillingException(BillingFailureKind.Indeterminate,
                    "The billing system returned a response that could not be processed. It is safe to retry the request.", ex)
                : FromStatus(ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (ApiException ex)
        {
            var errors = ProviderErrors(ex);
            _logger.LogWarning("Maxio {Operation} failed: {Method} {Path} returned HTTP {Status}. Provider errors: {Errors}",
                operation, ex.Method, ex.RequestUri.AbsolutePath, (int)ex.StatusCode, string.Join(" | ", errors));
            throw FromStatus(ex.StatusCode, errors, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out after {Timeout}.", operation, ex.Timeout);
            throw new SubscriptionBillingException(BillingFailureKind.Unavailable,
                "The billing system did not respond in time. It is safe to retry the request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation}: billing system unreachable.", operation);
            throw new SubscriptionBillingException(BillingFailureKind.Unavailable,
                "The billing system is unreachable right now. It is safe to retry the request.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applicable.", operation);
            throw new SubscriptionBillingException(BillingFailureKind.Unavailable,
                "The billing system is not available right now.", ex);
        }
    }

    private SubscriptionBillingException FromStatus(HttpStatusCode status, IReadOnlyList<string> errors, Exception inner)
    {
        var code = (int)status;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // OUR credentials were refused — the caller did nothing wrong.
            _logger.LogError("Maxio rejected the configured credentials (HTTP {Status}). Check Maxio:ApiKey / Maxio:Subdomain.", code);
            return new SubscriptionBillingException(BillingFailureKind.Unavailable, "The billing system is not available right now.", inner);
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new SubscriptionBillingException(BillingFailureKind.NotFound, "The requested billing record was not found.", inner);
        }

        if (status == (HttpStatusCode)429)
        {
            return new SubscriptionBillingException(BillingFailureKind.Unavailable, "The billing system is busy. Please retry shortly.", inner);
        }

        if (code is >= 400 and < 500)
        {
            var message = errors.Count > 0
                ? "The billing system rejected the request: " + string.Join("; ", errors)
                : "The billing system rejected the request.";
            return new SubscriptionBillingException(BillingFailureKind.Rejected, message, inner, errors);
        }

        return new SubscriptionBillingException(BillingFailureKind.Unavailable, "The billing system is not available right now.", inner);
    }

    /// <summary>Business error strings from the provider's typed (Case A) or raw (Case B) error body.</summary>
    private static IReadOnlyList<string> ProviderErrors(ApiException ex)
    {
        IEnumerable<string> errors = ex switch
        {
            ApiException<CreateCustomerError> e => e.Error.Match(
                onCustomerErrorResponseModel: m => m.Errors is null
                    ? Array.Empty<string>()
                    : m.Errors.Match(
                        onCustomerError: c => c.Customer is null ? Array.Empty<string>() : new[] { c.Customer },
                        onListOfString: list => list,
                        otherwise: _ => Array.Empty<string>()),
                otherwise: RawErrors),
            ApiException<CreateSubscriptionError> e => e.Error.Match(
                onErrorListResponseModel: m => m.Errors,
                otherwise: RawErrors),
            ApiException<UpdateSubscriptionError> e => e.Error.Match(
                onErrorListResponseModel: m => m.Errors,
                otherwise: RawErrors),
            ApiException<CancelSubscriptionError> e => e.Error.Match(
                onCancelSubscriptionErrorResponse: r => r.Match(
                    onErrorListResponseModel: m => m.Errors,
                    onSingleErrorResponseModel: s => new[] { s.Error },
                    otherwise: _ => Array.Empty<string>()),
                onNoContent: _ => Array.Empty<string>(),
                otherwise: RawErrors),
            ApiException<ListProductsForProductFamilyError> e => e.Error.Match(
                onString: s => new[] { s },
                otherwise: RawErrors),
            ApiException<RawError> e => RawErrors(e.Error),
            _ => Array.Empty<string>(),
        };

        return errors
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Length > 300 ? s[..300] : s)
            .Take(10)
            .ToList();
    }

    private static IReadOnlyList<string> RawErrors(RawError raw)
    {
        // A raw body may not be JSON at all (a gateway page); only a recognisable {"errors":[...]} is surfaced.
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsBytes());
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    return list.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToList();
                }

                if (doc.RootElement.TryGetProperty("error", out var single) && single.ValueKind == JsonValueKind.String)
                {
                    return new[] { single.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// One total time budget per API request. Reads are also cut when the caller disconnects; writes run on the
    /// budget alone so that a hang-up never interrupts a write Maxio may already be carrying out.
    /// </summary>
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _read;
        private readonly CancellationToken _caller;

        public Budget(TimeSpan total, CancellationToken caller)
        {
            _caller = caller;
            _budget = new CancellationTokenSource(total);
            _read = CancellationTokenSource.CreateLinkedTokenSource(_budget.Token, caller);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;
        public bool Expired => _budget.IsCancellationRequested;
        public bool CallerCanceled => _caller.IsCancellationRequested && !_budget.IsCancellationRequested;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }
}
