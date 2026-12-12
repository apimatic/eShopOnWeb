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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Maxio = MaxioAdvancedBilling.Models;
using CollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> on Maxio Advanced Billing. Maxio is the system of record: customers and
/// subscriptions are found by the reference keys in <see cref="MaxioReferences"/>, never by a local mapping.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Whole-call budget for a read endpoint (all pages and retries included).</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>Whole-call budget for subscribe: plans, customer find/create/find, subscription find/create/find.</summary>
    internal static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(60);

    /// <summary>Time allowed to re-find a record after a write failed or ran out of budget.</summary>
    internal static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(20);

    /// <summary>Maxio's largest page size for product listings.</summary>
    internal const int PlansPageSize = 200;

    /// <summary>Safety cap on the plans page walk (2,000 plans); hitting it marks the catalog incomplete.</summary>
    internal const int MaxPlanPages = 10;

    private static readonly TimeSpan PlansCacheLifetime = TimeSpan.FromSeconds(60);

    /// <summary>Site settings (architecture, currency) change rarely; they are re-read every 10 minutes.</summary>
    private static readonly TimeSpan SiteCacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Writes are sent once: no SDK resend on any status. A failed or unanswered write is settled by finding the
    /// record again (<see cref="KeyedConverge"/>), so a resend can never create a second customer or subscription.
    /// </summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedConverge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly string _productFamilyId;
    private readonly string _plansCacheKey;
    private readonly string _siteCacheKey;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        KeyedConverge converge,
        IMemoryCache cache,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _cache = cache;
        _logger = logger;
        // The family is addressed by its handle: handles are stable, numeric ids change when a site is re-seeded.
        _productFamilyId = "handle:" + options.Value.ProductFamilyHandle;
        _plansCacheKey = "maxio-plans:" + options.Value.ProductFamilyHandle;
        _siteCacheKey = "maxio-site:" + (options.Value.HasBaseUrl ? options.Value.BaseUrl : options.Value.Subdomain);
    }

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await GetPlansCoreAsync(budget.Token);
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "list subscription plans");
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.UnknownPlan, "A plan handle is required.");
        }

        var customerKey = MaxioReferences.CustomerKey(subscriber.UserName);

        // Not linked to the caller: once a write may have reached Maxio it is carried through on this budget, so a
        // caller that hangs up never leaves a half-known outcome; its retry finds the record.
        using var budget = new CancellationTokenSource(SubscribeBudget);
        try
        {
            SubscriptionPlan plan;
            SiteBilling site;
            using (var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token))
            {
                plan = await ResolveOfferedPlanAsync(planHandle.Trim(), readBudget.Token);
                site = await GetSiteBillingAsync(readBudget.Token);
            }

            var customer = await EnsureCustomerAsync(subscriber, customerKey, budget.Token);
            var subscriptionKey = MaxioReferences.SubscriptionKey(customerKey, plan.Handle);

            var outcome = await _converge.RunAsync(
                subscriptionKey,
                find: ct => FindSubscriptionAsync(subscriptionKey, customerKey, ct),
                write: ct => CreateSubscriptionAsync(customer.Id!.Value, plan.Handle, subscriptionKey, site.CollectionMethod, ct),
                settleWith: OutcomeMayExist,
                createdIfLandedAfter: OutcomeWasUnknown,
                SettleBudget,
                budget.Token);

            _logger.LogInformation(
                "Subscribe {CustomerKey} to {PlanHandle}: subscription {SubscriptionId} {Outcome}, state {State}.",
                customerKey, plan.Handle, outcome.Value.Id, outcome.Created ? "created" : "already existed",
                outcome.Value.State?.Value);

            return new SubscribeResult(ToBillingSubscription(outcome.Value), outcome.Created);
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "subscribe");
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        var customerKey = MaxioReferences.CustomerKey(userName);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            // A read never creates: a user Maxio does not know has no subscriptions.
            var customer = await FindCustomerAsync(customerKey, budget.Token);
            if (customer is null)
            {
                return Array.Empty<BillingSubscription>();
            }

            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
                cancellationToken: budget.Token);

            return responses
                .Select(r => r?.Subscription)
                .OfType<Maxio.Subscription>()
                .Where(s => s.Id is not null)
                .Select(ToBillingSubscription)
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    // ---- plans ---------------------------------------------------------------------------------------------------

    private async Task<SubscriptionPlanCatalog> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(_plansCacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var site = await GetSiteBillingAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = _productFamilyId,
                    Page = page,
                    PerPage = PlansPageSize,
                    // IncludeArchived left unset: archived plans are not on offer.
                },
                cancellationToken: cancellationToken);

            foreach (var product in items.Select(i => i?.Product))
            {
                if (product?.Handle is { Length: > 0 } handle && product.ArchivedAt is null)
                {
                    plans.Add(new SubscriptionPlan(
                        handle,
                        product.Name ?? handle,
                        product.Description,
                        product.PriceInCents,
                        product.Interval,
                        product.IntervalUnit?.Value,
                        site.Currency));
                }
            }

            if (items.Count < PlansPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Plan listing for family {ProductFamily} stopped at the {MaxPages}-page cap; result is incomplete.",
                _productFamilyId, MaxPlanPages);
        }

        var catalog = new SubscriptionPlanCatalog(plans, complete);
        if (complete)
        {
            _cache.Set(_plansCacheKey, catalog, PlansCacheLifetime);
        }

        return catalog;
    }

    /// <summary>What the billing site's settings decide for this integration.</summary>
    /// <param name="CollectionMethod">How subscription charges are collected without a card on file.</param>
    private sealed record SiteBilling(CollectionMethod CollectionMethod, string? Currency);

    /// <summary>
    /// eShopOnWeb captures no card, so charges are invoiced to the shopper instead of auto-charged
    /// (createSubscription.40); otherwise Maxio refuses the signup for want of a payment method. The invoicing method a
    /// site accepts depends on its architecture (createSubscription.1/.6): remittance on Relationship Invoicing sites,
    /// invoice on legacy statement-based sites.
    /// </summary>
    private async Task<SiteBilling> GetSiteBillingAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(_siteCacheKey, out SiteBilling? cached) && cached is not null)
        {
            return cached;
        }

        var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
        var relationshipInvoicing = response.Site?.RelationshipInvoicingEnabled;
        if (relationshipInvoicing is null)
        {
            // Not reported: assume the current (Relationship Invoicing) architecture, the one new sites get.
            _logger.LogWarning("Maxio did not report relationship_invoicing_enabled; collecting by remittance.");
        }

        var site = new SiteBilling(
            relationshipInvoicing == false ? CollectionMethod.Invoice : CollectionMethod.Remittance,
            response.Site?.Currency);
        _cache.Set(_siteCacheKey, site, SiteCacheLifetime);
        return site;
    }

    /// <summary>The plan a subscribe request names must be one this application offers: in the configured family's list.</summary>
    private async Task<SubscriptionPlan> ResolveOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await GetPlansCoreAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (!catalog.IsComplete)
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.CatalogIncomplete,
                "The plan list could not be read completely, so the requested plan cannot be confirmed. Try again later.");
        }

        throw new SubscriptionBillingException(SubscriptionBillingFailure.UnknownPlan,
            $"'{planHandle}' is not an available subscription plan. Use GET /api/subscription-plans to list them.");
    }

    // ---- customer ------------------------------------------------------------------------------------------------

    private async Task<Maxio.Customer> EnsureCustomerAsync(Subscriber subscriber, string customerKey,
        CancellationToken cancellationToken)
    {
        var outcome = await _converge.RunAsync(
            customerKey,
            find: ct => FindCustomerAsync(customerKey, ct),
            write: ct => CreateCustomerAsync(subscriber, customerKey, ct),
            settleWith: OutcomeMayExist,
            createdIfLandedAfter: OutcomeWasUnknown,
            SettleBudget,
            cancellationToken);

        if (outcome.Created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId} for {CustomerKey}.", outcome.Value.Id, customerKey);
        }

        return outcome.Value;
    }

    private async Task<Maxio.Customer?> FindCustomerAsync(string customerKey, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerKey },
                cancellationToken: cancellationToken);

            var customer = response.Customer;
            if (customer is null || customer.Id is null
                || !string.Equals(customer.Reference, customerKey, StringComparison.Ordinal))
            {
                _logger.LogError("Maxio returned a customer that does not carry reference {CustomerKey}; ignoring it.", customerKey);
                return null;
            }

            return customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Maxio.Customer> CreateCustomerAsync(Subscriber subscriber, string customerKey,
        CancellationToken cancellationToken)
    {
        var (firstName, lastName) = MaxioReferences.NamesFromEmail(subscriber.Email);
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new Maxio.CreateCustomerRequest
                {
                    Customer = new Maxio.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = subscriber.Email,
                        Reference = customerKey,
                    },
                },
            },
            SendOnce,
            cancellationToken);

        return response.Customer is { Id: not null } created
            ? created
            : throw new SubscriptionBillingException(SubscriptionBillingFailure.Unexpected,
                "The billing provider did not return the new customer record.");
    }

    // ---- subscription --------------------------------------------------------------------------------------------

    private async Task<Maxio.Subscription?> FindSubscriptionAsync(string subscriptionKey, string customerKey,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionKey },
                cancellationToken: cancellationToken);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                return null;
            }

            // Only a record carrying the exact key sent is this caller's subscription.
            if (subscription.Id is null
                || !string.Equals(subscription.Reference, subscriptionKey, StringComparison.Ordinal)
                || (subscription.Customer?.Reference is { } owner && !string.Equals(owner, customerKey, StringComparison.Ordinal)))
            {
                _logger.LogError("Maxio returned a subscription that does not match reference {SubscriptionKey}; ignoring it.",
                    subscriptionKey);
                return null;
            }

            return subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    private async Task<Maxio.Subscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionKey, CollectionMethod collectionMethod, CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new Maxio.CreateSubscriptionRequest
                {
                    Subscription = new Maxio.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = subscriptionKey,
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            SendOnce,
            cancellationToken);

        return response.Subscription is { Id: not null } created
            ? created
            : throw new SubscriptionBillingException(SubscriptionBillingFailure.Unexpected,
                "The billing provider did not return the new subscription.");
    }

    private static BillingSubscription ToBillingSubscription(Maxio.Subscription subscription) => new(
        subscription.Id!.Value,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.State?.Value ?? "unknown",
        // Maxio: "when the next regularly scheduled attempted charge will occur".
        subscription.CurrentPeriodEndsAt,
        subscription.CurrentPeriodStartedAt,
        subscription.CreatedAt);

    // ---- failure handling ----------------------------------------------------------------------------------------

    /// <summary>
    /// A write failure after which the record may exist: Maxio refused it (it may already hold the reference), or the
    /// outcome is unknown (no usable answer, a 5xx, an unreadable body, or the budget ran out mid-call).
    /// </summary>
    private static bool OutcomeMayExist(Exception ex) =>
        ex is ApiException or SdkConnectionException or OperationCanceledException;

    /// <summary>A record found after this failure was most likely created by our own write.</summary>
    private static bool OutcomeWasUnknown(Exception ex) =>
        ex is SdkConnectionException or OperationCanceledException
        || ex is ApiException { StatusCode: >= HttpStatusCode.InternalServerError }
        || ex is ResponseDeserializationException;

    /// <summary>
    /// Everything the SDK raises, plus our own budget running out. The caller's own cancellation is not a provider
    /// failure and propagates untouched.
    /// </summary>
    private static bool IsProviderFailure(Exception ex, CancellationToken callerToken) =>
        ex is SdkException || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    /// <summary>The one place SDK failures become <see cref="SubscriptionBillingException"/>.</summary>
    private SubscriptionBillingException Translate(Exception ex, string action)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> e:
                return Refused(e, action, e.Error.Match(
                    onCustomerErrorResponse1: body => MessagesOf(body.Errors),
                    otherwise: MessagesOf));

            case ApiException<CreateSubscriptionError> e:
                return Refused(e, action, e.Error.Match(
                    onErrorListResponse1: body => body.Errors,
                    otherwise: MessagesOf));

            case ApiException<ListProductsForProductFamilyError> e:
                var familyDetails = e.Error.Match(onString: message => (IReadOnlyList<string>)new[] { message }, otherwise: MessagesOf);
                if (e.StatusCode == HttpStatusCode.NotFound)
                {
                    // Our configuration names a family the site does not have: not the caller's fault.
                    _logger.LogError(ex, "Maxio has no product family {ProductFamily} (check Maxio:ProductFamilyHandle): {Details}",
                        _productFamilyId, string.Join("; ", familyDetails));
                    return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                        "Subscription plans are not available right now.", innerException: ex);
                }

                return Refused(e, action, familyDetails);

            case ApiException<FindSubscriptionError> e:
                return Refused(e, action, e.Error.Match(onNoContent: MessagesOf, otherwise: MessagesOf));

            case ApiException<RawError> e:
                return Refused(e, action, MessagesOf(e.Error));

            case ResponseDeserializationException e when (int)e.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio answered {Action} with a body that does not match {TargetType}.", action, e.TargetType);
                return new SubscriptionBillingException(SubscriptionBillingFailure.Unexpected,
                    "The billing provider returned a response that could not be processed.", innerException: ex);

            case ApiException e:
                // Includes an error body that does not match its declared shape: the status still stands.
                return Refused(e, action, Array.Empty<string>());

            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogWarning(ex, "Maxio did not answer in time to {Action}.", action);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider did not answer in time. It is safe to retry the request.", innerException: ex);

            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio could not be reached to {Action}.", action);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider could not be reached. It is safe to retry the request.", innerException: ex);

            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or could not be applied ({Action}).", action);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "Subscription billing is not available right now.", innerException: ex);

            default:
                _logger.LogError(ex, "Unexpected failure while trying to {Action}.", action);
                return new SubscriptionBillingException(SubscriptionBillingFailure.Unexpected,
                    "Subscription billing failed unexpectedly.", innerException: ex);
        }
    }

    private SubscriptionBillingException Refused(ApiException ex, string action, IReadOnlyList<string> details)
    {
        var status = (int)ex.StatusCode;
        var detailText = string.Join("; ", details);

        if (status is 401 or 403)
        {
            _logger.LogError(ex, "Maxio rejected our credentials ({Status}) while trying to {Action}. Check Maxio:ApiKey and Maxio:Subdomain.",
                status, action);
            return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "Subscription billing is not available right now.", innerException: ex);
        }

        if (status == 429 || status >= 500)
        {
            _logger.LogWarning(ex, "Maxio answered {Status} while trying to {Action}: {Details}", status, action, detailText);
            return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider is busy or unavailable. It is safe to retry the request.", innerException: ex);
        }

        _logger.LogWarning(ex, "Maxio refused to {Action} ({Status}): {Details}", action, status, detailText);
        return new SubscriptionBillingException(SubscriptionBillingFailure.Rejected,
            $"The billing provider refused to {action}.", details, ex);
    }

    private static IReadOnlyList<string> MessagesOf(Maxio.AnyOf.Errors1? errors) =>
        errors is null
            ? Array.Empty<string>()
            : errors.Match(
                onCustomerError: error => error.Customer is { } message ? new[] { message } : Array.Empty<string>(),
                onListOfString: list => list,
                otherwise: MessagesOf);

    /// <summary>Maxio error bodies are usually <c>{"errors": [...]}</c>; anything else (HTML from a proxy) is not echoed.</summary>
    private static IReadOnlyList<string> MessagesOf(RawError raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsString());
            return MessagesOf(document.RootElement);
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> MessagesOf(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object
            && (element.TryGetProperty("errors", out var inner) || element.TryGetProperty("error", out inner)))
        {
            element = inner;
        }

        return element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Take(10)
                .ToList(),
            JsonValueKind.Object => element.EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => $"{p.Name}: {p.Value.GetString()}")
                .Take(10)
                .ToList(),
            _ => Array.Empty<string>(),
        };
    }
}
