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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CustomersRequests = MaxioAdvancedBilling.Requests.Customers;
using MaxioModels = MaxioAdvancedBilling.Models;
using ProductFamiliesRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using SubscriptionsRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> over Maxio Advanced Billing — the single class that fronts the SDK.
/// <list type="bullet">
/// <item>Every endpoint request runs under one total budget (<see cref="RequestBudget"/>). Reads also stop when the
/// caller hangs up; writes run on the budget alone so a hang-up never cuts a write the provider may be carrying out.</item>
/// <item>Both writes (customer, subscription) go through <see cref="Converge"/>, keyed on what the request is for
/// (the user; the user + plan) and sent to Maxio as the record's <c>reference</c>, so repeats, races and dropped
/// calls settle against Maxio's own record.</item>
/// <item>Every SDK failure is translated, in this class, into a <see cref="BillingException"/> with a caller-safe message.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total wall-clock budget for one endpoint request (all SDK calls it makes).</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Products per page when reading the plan catalog (the operation's maximum).</summary>
    internal const int CatalogPageSize = 200;

    /// <summary>Page cap for the catalog read (2,000 plans). Hitting it marks the catalog incomplete.</summary>
    internal const int CatalogMaxPages = 10;

    private const string CustomerKeyPrefix = "eshop-customer:";
    private const string SubscriptionKeyPrefix = "eshop-subscription:";

    /// <summary>How long the site's invoicing architecture is cached.</summary>
    private static readonly TimeSpan SiteSettingsTtl = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _collectionMethodGate = new(1, 1);
    private (CollectionMethod Method, DateTimeOffset ExpiresAt)? _collectionMethod;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The customer key: one Maxio customer per eShopOnWeb user name.</summary>
    public static string CustomerKey(string userName) => CustomerKeyPrefix + NormalizeUserName(userName);

    /// <summary>The subscription key: one Maxio subscription per (eShopOnWeb user, plan handle).</summary>
    public static string SubscriptionKey(string userName, string planHandle) =>
        SubscriptionKeyPrefix + NormalizeUserName(userName) + ":" + planHandle;

    private static string NormalizeUserName(string userName) => userName.Trim().ToLowerInvariant();

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ---------------------------------------------------------------------------------------------
    // Public operations
    // ---------------------------------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted) =>
        RunBoundedAsync((read, _) => ReadCatalogAsync(read), requestAborted);

    public Task<SubscribeOutcome> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted) =>
        RunBoundedAsync(async (read, write) =>
        {
            var handle = planHandle?.Trim();
            if (string.IsNullOrEmpty(handle))
            {
                throw new BillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
            }

            // Cross-operation invariant: the plan must be one this application offers — a live product of the
            // configured family, as returned by ListProductsForProductFamily — checked before any write.
            var catalog = await ReadCatalogAsync(read);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (!catalog.IsComplete)
                {
                    throw new BillingException(BillingFailureKind.TemporarilyUnavailable,
                        "The plan list could not be read completely, so the plan could not be verified. Try again later.");
                }

                throw new BillingException(BillingFailureKind.InvalidRequest,
                    $"Plan {handle} is not an available subscription plan. See GET /api/subscription-plans.");
            }

            var customerKey = CustomerKey(subscriber.UserName);
            var customer = await _converge.Once(
                customerKey,
                ct => FindCustomerAsync(customerKey, ct),
                ct => CreateCustomerAsync(customerKey, subscriber, ct),
                write);
            LogConverged("customer", customerKey, customer.Outcome, customer.Value.Id);

            var subscriptionKey = SubscriptionKey(subscriber.UserName, plan.Handle);
            var customerId = customer.Value.Id!.Value;
            var subscription = await _converge.Once(
                subscriptionKey,
                ct => FindSubscriptionAsync(subscriptionKey, customerKey, ct),
                ct => CreateSubscriptionAsync(subscriptionKey, customerId, plan.Handle, ct),
                write);
            LogConverged("subscription", subscriptionKey, subscription.Outcome, subscription.Value.Id);

            return new SubscribeOutcome(ToBilledSubscription(subscription.Value), subscription.Outcome == ConvergeOutcome.Created);
        }, requestAborted);

    public Task<IReadOnlyList<BilledSubscription>> ListSubscriptionsAsync(string userName, CancellationToken requestAborted) =>
        RunBoundedAsync<IReadOnlyList<BilledSubscription>>(async (read, _) =>
        {
            // A read never creates a customer: no customer simply means no subscriptions yet.
            var customer = await FindCustomerAsync(CustomerKey(userName), read);
            if (customer is null)
            {
                return Array.Empty<BilledSubscription>();
            }

            IReadOnlyList<MaxioModels.SubscriptionResponse> responses;
            try
            {
                // CustomerId comes only from the reference lookup above — never from the caller.
                responses = await _client.Customers.ListCustomerSubscriptions(
                    new CustomersRequests.ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
                    cancellationToken: read);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, "ListCustomerSubscriptions");
            }

            return responses
                .Select(r => r?.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => ToBilledSubscription(s!))
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        }, requestAborted);

    // ---------------------------------------------------------------------------------------------
    // Budget
    // ---------------------------------------------------------------------------------------------

    private static async Task<T> RunBoundedAsync<T>(
        Func<CancellationToken, CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(RequestBudget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);
        try
        {
            return await body(read.Token, budget.Token);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new BillingException(BillingFailureKind.Timeout,
                "The billing provider did not answer in time. Retry the request; repeating it is safe.", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Catalog (paged read)
    // ---------------------------------------------------------------------------------------------

    private async Task<PlanCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var complete = false;

        for (var page = 1; page <= CatalogMaxPages; page++)
        {
            IReadOnlyList<MaxioModels.ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ProductFamiliesRequests.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + FamilyHandle,
                        Page = page,
                        PerPage = CatalogPageSize,
                    },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                throw ex.Error.Match(
                    onString: message =>
                    {
                        // 404: the configured family does not exist on this site — our configuration, not the caller's fault.
                        _logger.LogError("Maxio ListProductsForProductFamily returned {Status} for the configured product family: {ProviderMessage}",
                            (int)ex.StatusCode, Truncate(message));
                        return new BillingException(BillingFailureKind.ProviderError,
                            "Subscription plans are not available: the billing catalog is misconfigured.", ex, ex.StatusCode);
                    },
                    otherwise: raw => FromStatus(ex, raw.StatusCode, "ListProductsForProductFamily", raw.ReadAsString(), null));
            }
            catch (SdkException ex)
            {
                throw Translate(ex, "ListProductsForProductFamily");
            }

            var added = 0;
            foreach (var product in items.Select(i => i?.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                if (seen.Add(product.Handle))
                {
                    plans.Add(ToPlan(product));
                    added++;
                }
            }

            if (items.Count < CatalogPageSize)
            {
                complete = true; // a short (or empty) page is the provider's end of the list
                break;
            }

            if (added == 0)
            {
                break; // no progress: the provider keeps returning what we already have — stop, incomplete
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Maxio plan catalog read stopped before the end of the list ({Plans} plans read); reporting it as incomplete.",
                plans.Count);
        }

        return new PlanCatalog(FamilyHandle, plans, complete);
    }

    // ---------------------------------------------------------------------------------------------
    // Customer: find by reference / create with reference
    // ---------------------------------------------------------------------------------------------

    private async Task<MaxioModels.Customer?> FindCustomerAsync(string customerKey, CancellationToken ct)
    {
        MaxioModels.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new CustomersRequests.ReadCustomerByReferenceRequest { Reference = customerKey },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference yet
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "ReadCustomerByReference");
        }

        var customer = response.Customer;
        if (customer.Id is null || !string.Equals(customer.Reference, customerKey, StringComparison.Ordinal))
        {
            _logger.LogWarning("Maxio ReadCustomerByReference returned a customer that does not carry the requested reference {CustomerKey}; ignoring it.",
                customerKey);
            return null;
        }

        return customer;
    }

    private async Task<MaxioModels.Customer> CreateCustomerAsync(string customerKey, Subscriber subscriber, CancellationToken ct)
    {
        MaxioModels.CustomerResponse response;
        try
        {
            // Default SDK retries are kept for this POST: Maxio holds a customer reference unique, so a resend
            // cannot create a second customer, and Converge settles any refusal against the stored record.
            response = await _client.Customers.CreateCustomer(
                new CustomersRequests.CreateCustomerOperationRequest
                {
                    Body = new MaxioModels.CreateCustomerRequest
                    {
                        Customer = new MaxioModels.CreateCustomer
                        {
                            FirstName = subscriber.FirstName,
                            LastName = subscriber.LastName,
                            Email = subscriber.Email,
                            Reference = customerKey,
                        },
                    },
                },
                cancellationToken: ct);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => Rejected(ex, "CreateCustomer", customerKey, CustomerErrors(body)),
                otherwise: raw => FromStatus(ex, raw.StatusCode, "CreateCustomer", raw.ReadAsString(), customerKey));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "CreateCustomer", customerKey);
        }

        if (response.Customer.Id is null)
        {
            throw new BillingException(BillingFailureKind.ProviderError,
                "The billing provider returned an incomplete customer record.", providerStatus: HttpStatusCode.OK);
        }

        return response.Customer;
    }

    private static IReadOnlyList<string> CustomerErrors(MaxioModels.CustomerErrorResponse1 body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match<IReadOnlyList<string>>(
                onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list.Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
                otherwise: _ => Array.Empty<string>());

    // ---------------------------------------------------------------------------------------------
    // Subscription: find by reference / create with reference
    // ---------------------------------------------------------------------------------------------

    private async Task<MaxioModels.Subscription?> FindSubscriptionAsync(string subscriptionKey, string customerKey, CancellationToken ct)
    {
        MaxioModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.FindSubscription(
                new SubscriptionsRequests.FindSubscriptionRequest { Reference = subscriptionKey },
                cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            var failure = ex.Error.Match<BillingException?>(
                onNoContent: _ => null, // 404: no subscription holds this reference yet
                otherwise: raw => FromStatus(ex, raw.StatusCode, "FindSubscription", raw.ReadAsString(), subscriptionKey));
            if (failure is null)
            {
                return null;
            }

            throw failure;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "FindSubscription", subscriptionKey);
        }

        var subscription = response.Subscription;
        if (subscription?.Id is null || !string.Equals(subscription.Reference, subscriptionKey, StringComparison.Ordinal))
        {
            return null;
        }

        var owner = subscription.Customer?.Reference;
        if (owner is not null && !string.Equals(owner, customerKey, StringComparison.Ordinal))
        {
            // The reference we derive for this user + plan is held by someone else's subscription. Never hand
            // another customer's subscription to this caller.
            _logger.LogError("Maxio subscription {SubscriptionId} holds reference {SubscriptionKey} but belongs to a different customer.",
                subscription.Id, subscriptionKey);
            throw new BillingException(BillingFailureKind.ProviderError,
                "The subscription could not be matched to your billing account. Contact support.");
        }

        return subscription;
    }

    private async Task<MaxioModels.Subscription> CreateSubscriptionAsync(
        string subscriptionKey, int customerId, string productHandle, CancellationToken ct)
    {
        var collectionMethod = await ResolveCardlessCollectionMethodAsync(ct);

        MaxioModels.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(
                new SubscriptionsRequests.CreateSubscriptionOperationRequest
                {
                    Body = new MaxioModels.CreateSubscriptionRequest
                    {
                        Subscription = new MaxioModels.CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId,
                            Reference = subscriptionKey,
                            // No card is captured in this flow, so the subscription is invoiced rather than charged
                            // automatically, with the method the site's invoicing architecture accepts.
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                // No SDK resends for this write: Maxio is not documented to hold a subscription reference unique,
                // so a resend could create a second subscription. Recovery is Converge's re-find.
                requestOptions: new RequestOptions { MaxRetries = 0 },
                cancellationToken: ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Rejected(ex, "CreateSubscription", subscriptionKey, body.Errors),
                otherwise: raw => FromStatus(ex, raw.StatusCode, "CreateSubscription", raw.ReadAsString(), subscriptionKey));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, "CreateSubscription", subscriptionKey);
        }

        if (response.Subscription?.Id is null)
        {
            throw new BillingException(BillingFailureKind.ProviderError,
                "The billing provider returned an incomplete subscription record.", providerStatus: HttpStatusCode.OK);
        }

        return response.Subscription;
    }

    // ---------------------------------------------------------------------------------------------
    // Site architecture → payment collection method for a subscription with no payment method on file
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Maxio refuses an automatically-collected paid signup with no payment method on file. Without a card the
    /// subscription must be invoiced: <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy
    /// statement-based sites (any other value is invalid for the architecture). The architecture is read from the
    /// site and cached; it changes only by a site migration.
    /// </summary>
    private async Task<CollectionMethod> ResolveCardlessCollectionMethodAsync(CancellationToken ct)
    {
        var cached = _collectionMethod;
        if (cached is not null && cached.Value.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Value.Method;
        }

        await _collectionMethodGate.WaitAsync(ct);
        try
        {
            cached = _collectionMethod;
            if (cached is not null && cached.Value.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.Value.Method;
            }

            MaxioModels.SiteResponse response;
            try
            {
                response = await _client.Sites.ReadSite(cancellationToken: ct);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, "ReadSite");
            }

            var method = response.Site.RelationshipInvoicingEnabled == false
                ? CollectionMethod.Invoice
                : CollectionMethod.Remittance;
            _logger.LogInformation("Maxio site uses {Architecture}; card-less subscriptions are created with payment collection method {Method}.",
                response.Site.RelationshipInvoicingEnabled == false ? "statement-based invoicing" : "Relationship Invoicing", method);

            _collectionMethod = (method, DateTimeOffset.UtcNow.Add(SiteSettingsTtl));
            return method;
        }
        finally
        {
            _collectionMethodGate.Release();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Mapping
    // ---------------------------------------------------------------------------------------------

    private static SubscriptionPlan ToPlan(MaxioModels.Product product) => new(
        product.Id,
        product.Handle!,
        string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
        product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.ToString());

    private static BilledSubscription ToBilledSubscription(MaxioModels.Subscription subscription) => new(
        subscription.Id!.Value,
        subscription.Reference,
        subscription.State?.ToString() ?? "unknown",
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.ToString(),
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    // ---------------------------------------------------------------------------------------------
    // Error translation — one ladder for every operation
    // ---------------------------------------------------------------------------------------------

    private BillingException Rejected(ApiException ex, string operation, string? key, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} rejected the request (key {Key}) with {Status}: {ProviderErrors}",
            operation, key, (int)ex.StatusCode, string.Join(" | ", errors.Select(Truncate)));

        return (int)ex.StatusCode switch
        {
            401 or 403 or 404 or 429 or >= 500 => FromStatus(ex, ex.StatusCode, operation, null, key),
            _ => new BillingException(BillingFailureKind.Rejected,
                "The billing provider rejected the request.", ex, ex.StatusCode, errors),
        };
    }

    private BillingException FromStatus(Exception ex, HttpStatusCode status, string operation, string? rawBody, string? key)
    {
        var code = (int)status;
        if (rawBody is not null)
        {
            // A 429 body carries the provider's support reference; error bodies carry no card data in this scope.
            _logger.LogWarning("Maxio {Operation} failed (key {Key}) with {Status}: {ProviderBody}", operation, key, code, Truncate(rawBody));
        }

        return code switch
        {
            401 or 403 => LogAndReturn(LogLevel.Error, new BillingException(BillingFailureKind.ProviderError,
                "The billing provider is unavailable.", ex, status), operation, "credentials were rejected"),
            429 => new BillingException(BillingFailureKind.TemporarilyUnavailable,
                "The billing provider is busy. Try again shortly.", ex, status),
            400 or 409 or 422 => new BillingException(BillingFailureKind.Rejected,
                "The billing provider rejected the request.", ex, status),
            >= 500 => new BillingException(BillingFailureKind.ProviderError,
                "The billing provider is unavailable.", ex, status),
            _ => new BillingException(BillingFailureKind.ProviderError,
                "The billing provider returned an unexpected response.", ex, status),
        };
    }

    private BillingException Translate(SdkException ex, string operation, string? key = null)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                return FromStatus(ex, raw.StatusCode, operation, raw.Error.ReadAsString(), key);

            case ResponseDeserializationException unreadable:
                // 2xx: the outcome is unknown (it may have succeeded); otherwise only the error detail was lost.
                _logger.LogError(ex, "Maxio {Operation} (key {Key}) answered {Status} with a body that could not be read as {TargetType}.",
                    operation, key, (int)unreadable.StatusCode, unreadable.TargetType.Name);
                return (int)unreadable.StatusCode is >= 200 and < 300
                    ? new BillingException(BillingFailureKind.ProviderError,
                        "The billing provider returned a response that could not be processed.", ex, unreadable.StatusCode)
                    : FromStatus(ex, unreadable.StatusCode, operation, null, key);

            case ApiException api:
                return FromStatus(ex, api.StatusCode, operation, null, key);

            case SdkTimeoutException timeout:
                _logger.LogWarning("Maxio {Operation} (key {Key}) did not answer within {Timeout}.", operation, key, timeout.Timeout);
                return new BillingException(BillingFailureKind.Timeout,
                    "The billing provider did not answer in time. Retry the request; repeating it is safe.", ex);

            case SdkConnectionException:
                _logger.LogWarning(ex.InnerException, "Maxio {Operation} (key {Key}) could not be reached.", operation, key);
                return new BillingException(BillingFailureKind.ProviderError,
                    "The billing provider could not be reached. Retry the request; repeating it is safe.", ex);

            case AuthSchemeException:
                _logger.LogError(ex.InnerException, "Maxio {Operation}: credentials are missing or could not be applied.", operation);
                return new BillingException(BillingFailureKind.ProviderError, "The billing provider is unavailable.", ex);

            default:
                _logger.LogError(ex, "Maxio {Operation} (key {Key}) failed.", operation, key);
                return new BillingException(BillingFailureKind.ProviderError, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException LogAndReturn(LogLevel level, BillingException exception, string operation, string reason)
    {
        _logger.Log(level, "Maxio {Operation}: {Reason} (HTTP {Status}). Check the Maxio:ApiKey / Maxio:Subdomain / Maxio:BaseUrl configuration.",
            operation, reason, (int?)exception.ProviderStatus);
        return exception;
    }

    private void LogConverged(string record, string key, ConvergeOutcome outcome, int? id) =>
        _logger.LogInformation("Maxio {Record} {Key}: {Outcome} (id {Id}).", record, key, outcome, id);

    private static string Truncate(string? value) =>
        value is null ? string.Empty : value.Length <= 500 ? value : value[..500] + "…";
}
