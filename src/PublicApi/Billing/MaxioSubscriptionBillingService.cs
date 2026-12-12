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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK. Every SDK call runs inside a total time budget, and every SDK
/// failure is translated here into <see cref="BillingException"/> (caller-safe message + distinct kind).
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    public const int PlansPerPage = 200;  // the provider's maximum page size
    public const int MaxPlanPages = 10;   // page cap: never trust the provider alone to end the loop

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.RequestBudgetSeconds);

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);
        return await Guard("list plans", budget, requestAborted, () => LoadPlansAsync(read.Token));
    }

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var cacheKey = "maxio:plans:" + _settings.ProductFamilyHandle;
        if (_settings.PlanCacheSeconds > 0 && _cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(p => p.Product))
            {
                if (ToPlan(product) is { } plan) plans.Add(plan);
            }

            if (products.Count < PlansPerPage)
            {
                complete = true; // a short (or empty) page is the last one
                break;
            }
        }

        if (!complete)
            _logger.LogWarning("Plan listing for product family {Family} stopped at the page cap ({MaxPages} pages); the result is partial.",
                _settings.ProductFamilyHandle, MaxPlanPages);

        var catalog = new PlanCatalog(plans, complete);
        if (complete && _settings.PlanCacheSeconds > 0)
            _cache.Set(cacheKey, catalog, TimeSpan.FromSeconds(_settings.PlanCacheSeconds));
        return catalog;
    }

    private static SubscriptionPlan? ToPlan(Product? product)
    {
        // Offer only products that can be subscribed to through this API: named, priced, live, and not
        // requiring card capture (eShopOnWeb has no payment-method collection flow).
        if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.PriceInCents is null) return null;
        if (product.ArchivedAt is not null || product.RequireCreditCard == true) return null;

        return new SubscriptionPlan(
            Handle: product.Handle,
            Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            Description: product.Description,
            PriceInCents: product.PriceInCents.Value,
            Interval: product.Interval,
            IntervalUnit: product.IntervalUnit?.Value,
            ProductId: product.Id);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(BillingFailure.InvalidRequest, "A planHandle is required. Use GET /api/subscription-plans to list the available plans.");
        planHandle = planHandle.Trim();

        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);

        // Invariant: only a plan the configured family's listing returns may be subscribed to.
        var catalog = await Guard("list plans", budget, requestAborted, () => LoadPlansAsync(read.Token));
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (!catalog.IsComplete)
                throw new BillingException(BillingFailure.TemporarilyUnavailable,
                    "The plan list could not be read completely, so the plan could not be verified. Please retry.");
            throw new BillingException(BillingFailure.InvalidRequest,
                $"'{planHandle}' is not an available plan. Use GET /api/subscription-plans to list the available plans.");
        }

        // From here on the work runs on the budget alone: a caller hanging up must not cut a write the
        // provider may already be carrying out — its retry will find the record.
        var writeToken = budget.Token;
        var customerRef = BillingReferences.CustomerReference(user.UserName);

        var customer = await Guard("ensure customer", budget, requestAborted, () => _converge.Once<Customer>(
            "customer:" + customerRef,
            ct => FindCustomerAsync(customerRef, ct),
            ct => CreateCustomerAsync(user, customerRef, ct),
            writeToken));
        LogConverged("customer", customer.Value.Id, customer.Created, customer.Reconciled);
        var customerId = customer.Value.Id!.Value; // FindCustomerAsync/CreateCustomerAsync guarantee an id

        // eShopOnWeb has no card capture, so the subscription is billed by invoice rather than charged
        // automatically at signup (which Maxio refuses without a payment method on file).
        var collectionMethod = await Guard("read site", budget, requestAborted, () => GetCollectionMethodAsync(writeToken));

        var subscriptionRef = BillingReferences.SubscriptionReference(customerRef, plan.Handle);
        var subscription = await Guard("subscribe", budget, requestAborted, () => _converge.Once<Subscription>(
            "subscription:" + subscriptionRef,
            ct => FindSubscriptionAsync(subscriptionRef, customerId, ct),
            ct => CreateSubscriptionAsync(plan.Handle, customerId, subscriptionRef, collectionMethod, ct),
            writeToken));
        LogConverged("subscription", subscription.Value.Id, subscription.Created, subscription.Reconciled);

        var summary = ToSummary(subscription.Value, plan)
            ?? throw new BillingException(BillingFailure.ProviderUnavailable, "The billing provider returned an incomplete subscription.");
        _logger.LogInformation("Subscription {SubscriptionId} for plan {Plan}: state {State}, created {Created}.",
            summary.Id, plan.Handle, summary.State, subscription.Created);
        return new SubscribeResult(summary, subscription.Created);
    }

    private void LogConverged(string what, int? id, bool created, bool reconciled)
    {
        if (reconciled)
            _logger.LogWarning("Maxio {What} {Id}: the write failed ambiguously and the existing record was found by reference.", what, id);
        else
            _logger.LogInformation("Maxio {What} {Id}: {Outcome}.", what, id, created ? "created" : "already existed");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return Matches(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference
        }
    }

    private Customer? Matches(Customer? customer, string reference)
    {
        if (customer?.Id is not null && string.Equals(customer.Reference, reference, StringComparison.Ordinal))
            return customer;
        if (customer is not null)
            _logger.LogWarning("Maxio customer lookup returned a record that does not carry the requested reference; treating it as not found.");
        return null;
    }

    private async Task<Customer> CreateCustomerAsync(BillingUser user, string reference, CancellationToken ct)
    {
        var (firstName, lastName) = BillingReferences.NameFor(user);
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = user.Email,
                        Reference = reference,
                    },
                },
            },
            cancellationToken: ct);

        return Matches(response.Customer, reference)
            ?? throw new BillingException(BillingFailure.ProviderUnavailable, "The billing provider returned an incomplete customer.");
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            var subscription = response.Subscription;
            if (subscription?.Id is not null
                && string.Equals(subscription.Reference, reference, StringComparison.Ordinal)
                && (subscription.Customer?.Id is null || subscription.Customer.Id == customerId))
                return subscription;

            if (subscription is not null)
                _logger.LogWarning("Maxio subscription lookup returned a record that does not match the requested reference/customer; treating it as not found.");
            return null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404: no subscription holds this reference
        }
    }

    /// <summary>
    /// The non-automatic collection method valid for the site's architecture: <c>remittance</c> on
    /// Relationship Invoicing sites, <c>invoice</c> on (legacy) statement-based sites. Cached for the
    /// process lifetime — it is a site setting. Unknown architecture fails closed (no write is sent).
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken ct)
    {
        const string cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null) return cached;

        var site = await _client.Sites.ReadSite(cancellationToken: ct);
        CollectionMethod method = site.Site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => throw new BillingException(BillingFailure.ProviderUnavailable,
                "Billing is not available: the billing site's invoicing architecture could not be determined."),
        };
        _cache.Set(cacheKey, method);
        return method;
    }

    private async Task<Subscription> CreateSubscriptionAsync(string planHandle, int customerId, string reference, CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: ct);

        return response.Subscription is { Id: not null } created
            ? created
            : throw new BillingException(BillingFailure.ProviderUnavailable, "The billing provider returned an incomplete subscription.");
    }

    // ---------------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(string userName, CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);
        var customerRef = BillingReferences.CustomerReference(userName);

        return await Guard("list subscriptions", budget, requestAborted, async () =>
        {
            // A read never creates a customer: no customer means no subscriptions.
            var customer = await FindCustomerAsync(customerRef, read.Token);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionSummary>)Array.Empty<SubscriptionSummary>();

            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: read.Token);

            return responses
                .Select(r => ToSummary(r.Subscription, plan: null))
                .OfType<SubscriptionSummary>()
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        });
    }

    // ---------------------------------------------------------------- mapping

    private static SubscriptionSummary? ToSummary(Subscription? s, SubscriptionPlan? plan)
    {
        if (s?.Id is null) return null;
        return new SubscriptionSummary(
            Id: s.Id.Value,
            Reference: s.Reference,
            State: s.State?.Value ?? "unknown",
            PlanHandle: s.Product?.Handle ?? plan?.Handle,
            PlanName: s.Product?.Name ?? plan?.Name,
            PriceInCents: s.ProductPriceInCents ?? plan?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval ?? plan?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value ?? plan?.IntervalUnit,
            NextBillingAt: s.CurrentPeriodEndsAt,
            NextAssessmentAt: s.NextAssessmentAt,
            CurrentPeriodStartedAt: s.CurrentPeriodStartedAt,
            ActivatedAt: s.ActivatedAt,
            CreatedAt: s.CreatedAt);
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>
    /// The one place SDK failures become <see cref="BillingException"/>. The caller's own cancellation
    /// passes through untouched; the budget running out becomes <see cref="BillingFailure.Timeout"/>.
    /// </summary>
    private async Task<T> Guard<T>(string operation, CancellationTokenSource budget, CancellationToken requestAborted, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            throw; // the caller went away — not a provider failure
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} did not finish within the {Budget}s budget.", operation, _settings.RequestBudgetSeconds);
            throw new BillingException(BillingFailure.Timeout,
                "The billing provider did not answer in time. Retrying is safe: a repeated request never creates a duplicate.", null, ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Rejected(operation, ex, body.Errors),
                otherwise: raw => FromStatus(operation, ex, raw));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => Rejected(operation, ex, CustomerErrorMessages(body)),
                otherwise: raw => FromStatus(operation, ex, raw));
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ => Log(operation, ex, new BillingException(BillingFailure.ProviderUnavailable,
                    "The subscription catalog is not available (the configured product family was not found).", ex.StatusCode, ex)),
                otherwise: raw => FromStatus(operation, ex, raw));
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onNoContent: raw => FromStatus(operation, ex, raw),
                otherwise: raw => FromStatus(operation, ex, raw));
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(operation, ex, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown (writes were already re-found by reference in Converge).
            // non-2xx: the provider refused and only the detail was lost.
            throw Log(operation, ex, new BillingException(BillingFailure.ProviderUnavailable,
                "The billing provider returned a response that could not be processed.", ex.StatusCode, ex));
        }
        catch (ApiException ex)
        {
            throw Log(operation, ex, new BillingException(BillingFailure.ProviderUnavailable,
                "The billing provider rejected the request.", ex.StatusCode, ex));
        }
        catch (SdkTimeoutException ex)
        {
            throw Log(operation, ex, new BillingException(BillingFailure.Timeout,
                "The billing provider did not answer in time. Retrying is safe: a repeated request never creates a duplicate.", null, ex));
        }
        catch (SdkConnectionException ex)
        {
            throw Log(operation, ex, new BillingException(BillingFailure.TemporarilyUnavailable,
                "The billing provider could not be reached. Retrying is safe: a repeated request never creates a duplicate.", null, ex));
        }
        catch (AuthSchemeException ex)
        {
            throw Log(operation, ex, new BillingException(BillingFailure.ProviderUnavailable,
                "Billing is not available: the provider credentials are not configured.", null, ex));
        }
    }

    private BillingException Rejected(string operation, ApiException ex, IEnumerable<string> messages)
    {
        var detail = string.Join(" ", messages.Where(m => !string.IsNullOrWhiteSpace(m)));
        return Log(operation, ex, new BillingException(BillingFailure.Rejected,
            string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex.StatusCode, ex));
    }

    private BillingException FromStatus(string operation, ApiException ex, RawError raw)
    {
        var status = (int)ex.StatusCode;
        if (status == 429)
        {
            // Maxio's throttling body carries a support reference — keep it in our logs (not on the wire).
            _logger.LogWarning("Maxio {Operation} was throttled (429): {Body}", operation, SafeBody(raw));
        }

        var failure = status switch
        {
            429 or 503 => BillingFailure.TemporarilyUnavailable,
            401 or 403 => BillingFailure.ProviderUnavailable, // OUR credentials — not the caller's fault
            _ => BillingFailure.ProviderUnavailable,
        };
        var message = failure == BillingFailure.TemporarilyUnavailable
            ? "The billing provider is busy. Please retry shortly."
            : "The billing provider could not complete the request.";
        return Log(operation, ex, new BillingException(failure, message, ex.StatusCode, ex));
    }

    private static string SafeBody(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return text.Length > 500 ? text[..500] : text;
        }
        catch (Exception)
        {
            return "(unreadable)";
        }
    }

    private static IEnumerable<string> CustomerErrorMessages(CustomerErrorResponse1 body)
    {
        if (body.Errors is null) return Array.Empty<string>();
        return body.Errors.Match(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
            onListOfString: list => list,
            otherwise: _ => Array.Empty<string>());
    }

    private BillingException Log(string operation, Exception ex, BillingException translated)
    {
        var level = translated.Failure == BillingFailure.Rejected ? LogLevel.Warning : LogLevel.Error;
        _logger.Log(level, ex, "Maxio {Operation} failed: {Failure} (provider status {Status}, {ExceptionType}).",
            operation, translated.Failure, translated.ProviderStatus is { } s ? (int)s : null, ex.GetType().Name);
        return translated;
    }
}
