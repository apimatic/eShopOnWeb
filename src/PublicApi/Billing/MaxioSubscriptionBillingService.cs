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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioModels = MaxioAdvancedBilling.Models;
using CustomerRequests = MaxioAdvancedBilling.Requests.Customers;
using FamilyRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using SubscriptionRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
/// Maxio is the system of record: nothing about customers or subscriptions is stored locally, and every
/// repeat is settled against Maxio by reference (see <see cref="Converge"/>).
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Maxio's maximum <c>per_page</c>.</summary>
    internal const int CatalogPageSize = 200;

    /// <summary>Page cap for one catalog walk: the backstop that does not depend on the provider.</summary>
    internal const int CatalogMaxPages = 10;

    /// <summary>
    /// Writes are never resent by the SDK: Converge owns repeats, and a provider/proxy that answers
    /// 429/503 after acting would otherwise receive the write twice.
    /// </summary>
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly MaxioSiteProfile _siteProfile;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Converge converge,
        MaxioSiteProfile siteProfile,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _siteProfile = siteProfile;
        _cache = cache;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!;

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = ReadBudget(requestAborted);
        try
        {
            return await LoadCatalogAsync(budget.Token);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            throw Translate(ex, "ListProductsForProductFamily");
        }
    }

    private async Task<PlanCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        var cacheKey = "maxio:catalog:" + FamilyHandle;
        if (_cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        var seenHandles = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<MaxioModels.ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new FamilyRequests.ListProductsForProductFamilyRequest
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
                    onString: _ => Misconfigured(ex, "ListProductsForProductFamily",
                        "The configured product family was not found in the billing system."),
                    otherwise: _ => Translate(ex, "ListProductsForProductFamily"));
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex, "ListProductsForProductFamily");
            }

            var added = 0;
            foreach (var product in items.Select(i => i.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                if (seenHandles.Add(product.Handle))
                {
                    added++;
                    plans.Add(new SubscriptionPlan(
                        product.Id,
                        product.Handle,
                        product.Name ?? product.Handle,
                        product.Description,
                        product.PriceInCents,
                        product.Interval,
                        product.IntervalUnit?.Value,
                        product.RequireCreditCard));
                }
            }

            if (items.Count < CatalogPageSize)
            {
                break; // a short (or empty) page is the last one
            }

            if (added == 0 || page >= CatalogMaxPages)
            {
                // Full page but no progress, or the page cap: the answer may be incomplete — say so in the result.
                truncated = true;
                _logger.LogWarning("Maxio plan catalog read stopped after {Pages} pages; the result is marked truncated.", page);
                break;
            }
        }

        var catalog = new PlanCatalog(plans, truncated);
        if (!truncated && _settings.CatalogCacheDuration > TimeSpan.Zero)
        {
            _cache.Set(cacheKey, catalog, _settings.CatalogCacheDuration);
        }

        return catalog;
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.");
        }

        // Cross-operation invariant: the plan must be one the configured family's listing returned.
        SubscriptionPlan plan;
        MaxioModels.Enums.CollectionMethod collectionMethod;
        using (var readBudget = ReadBudget(requestAborted))
        {
            PlanCatalog catalog;
            try
            {
                catalog = await LoadCatalogAsync(readBudget.Token);
            }
            catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
            {
                throw Translate(ex, "ListProductsForProductFamily");
            }

            var match = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (match is null)
            {
                throw catalog.Truncated
                    ? new BillingException(BillingErrorKind.CatalogIncomplete,
                        "The plan catalog could not be read completely; please try again later.")
                    : new BillingException(BillingErrorKind.InvalidRequest, $"Unknown plan '{planHandle}'.");
            }

            plan = match;

            // This store captures no card. Maxio assesses signup charges at once, so a plan that requires a card
            // (or does not say) would be refused at signup: refuse it here, before any write.
            if (plan.RequiresPaymentMethod != false)
            {
                throw new BillingException(BillingErrorKind.InvalidRequest,
                    $"The plan '{plan.Handle}' requires a payment card, which this store does not capture.");
            }

            // Without a payment method the default (automatic) collection charges the signup balance and is
            // refused; pick the non-charging collection method the site's invoicing architecture accepts.
            try
            {
                collectionMethod = await _siteProfile.NoCardCollectionMethodAsync(readBudget.Token);
            }
            catch (Exception ex) when (ex is SdkException
                                       || (ex is OperationCanceledException && !requestAborted.IsCancellationRequested))
            {
                throw Translate(ex, "ReadSite");
            }
        }

        // From here on we write: run on the operation budget alone, never on the caller's abort token,
        // so a caller hanging up cannot cut a write Maxio may already be carrying out.
        using var writeBudget = new CancellationTokenSource(_settings.OperationBudget);
        var ct = writeBudget.Token;

        var customer = await EnsureCustomerAsync(subscriber, ct);
        var customerId = customer.Id
            ?? throw new BillingException(BillingErrorKind.Unavailable, "The billing system returned an incomplete customer record.");

        var reference = SubscriptionReference(subscriber, plan.Handle);
        ConvergeResult<MaxioModels.Subscription> result;
        try
        {
            result = await _converge.OnceAsync(
                "subscription:" + reference,
                find: token => FindSubscriptionAsync(reference, token),
                write: token => CreateSubscriptionAsync(customerId, plan.Handle, reference, collectionMethod, token),
                isUnsettled: IsUnsettledWrite,
                settleBudget: _settings.SettleBudget,
                ct);
        }
        catch (UnsettledWriteException ex)
        {
            throw OutcomeUnknown(ex, "CreateSubscription");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponse1: body => Rejected(ex, "CreateSubscription", body.Errors),
                otherwise: _ => Translate(ex, "CreateSubscription"));
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw Translate(ex, "CreateSubscription");
        }

        if (result.SettledAfterFailure)
        {
            _logger.LogInformation("Maxio subscription write settled by find after a failed call (subscription {SubscriptionId}).",
                result.Value.Id);
        }

        return new SubscribeResult(Map(result.Value), result.Created);
    }

    /// <summary>The subscription repeat key: the user and the plan they asked for.</summary>
    internal static string SubscriptionReference(Subscriber subscriber, string planHandle) =>
        subscriber.Reference + ":" + planHandle;

    private async Task<MaxioModels.Customer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        try
        {
            var result = await _converge.OnceAsync(
                "customer:" + subscriber.Reference,
                find: token => FindCustomerAsync(subscriber.Reference, token),
                write: token => CreateCustomerAsync(subscriber, token),
                isUnsettled: IsUnsettledWrite,
                settleBudget: _settings.SettleBudget,
                ct);

            if (result.SettledAfterFailure)
            {
                _logger.LogInformation("Maxio customer write settled by find after a failed call (customer {CustomerId}).",
                    result.Value.Id);
            }

            return result.Value;
        }
        catch (UnsettledWriteException ex)
        {
            throw OutcomeUnknown(ex, "CreateCustomer");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponse1: body => Rejected(ex, "CreateCustomer", CustomerErrors(body)),
                otherwise: _ => Translate(ex, "CreateCustomer"));
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw Translate(ex, "CreateCustomer");
        }
    }

    private async Task<MaxioModels.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new CustomerRequests.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            var customer = response.Customer;
            if (!string.Equals(customer.Reference, reference, StringComparison.Ordinal))
            {
                // Never take a record that does not carry the key we asked for.
                _logger.LogWarning("Maxio customer lookup returned a record whose reference does not match the requested key.");
                return null;
            }

            return customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference yet
        }
    }

    private async Task<MaxioModels.Customer> CreateCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var (firstName, lastName) = NamesFor(subscriber);
        var response = await _client.Customers.CreateCustomer(
            new CustomerRequests.CreateCustomerOperationRequest
            {
                Body = new MaxioModels.CreateCustomerRequest
                {
                    Customer = new MaxioModels.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = subscriber.Email,
                        Reference = subscriber.Reference,
                    },
                },
            },
            WriteOnce,
            ct);

        _logger.LogInformation("Created Maxio customer {CustomerId}.", response.Customer.Id);
        return response.Customer;
    }

    /// <summary>
    /// eShop users have no first/last name; Maxio requires both. The email local part stands in for the
    /// first name and a fixed label for the last name.
    /// </summary>
    internal static (string FirstName, string LastName) NamesFor(Subscriber subscriber)
    {
        var at = subscriber.Email.IndexOf('@');
        var local = at > 0 ? subscriber.Email[..at] : subscriber.Reference;
        if (string.IsNullOrWhiteSpace(local))
        {
            local = "eShop";
        }

        return (local, "Customer");
    }

    private async Task<MaxioModels.Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new SubscriptionRequests.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);

            var subscription = response.Subscription;
            if (subscription is null)
            {
                throw new BillingException(BillingErrorKind.Unavailable,
                    "The billing system returned an incomplete subscription record.");
            }

            if (!string.Equals(subscription.Reference, reference, StringComparison.Ordinal))
            {
                _logger.LogWarning("Maxio subscription lookup returned a record whose reference does not match the requested key.");
                return null;
            }

            return subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404: no subscription holds this reference yet
        }
    }

    private async Task<MaxioModels.Subscription> CreateSubscriptionAsync(
        int customerId, string productHandle, string reference,
        MaxioModels.Enums.CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new SubscriptionRequests.CreateSubscriptionOperationRequest
            {
                Body = new MaxioModels.CreateSubscriptionRequest
                {
                    Subscription = new MaxioModels.CreateSubscription
                    {
                        ProductHandle = productHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            WriteOnce,
            ct);

        var subscription = response.Subscription
            ?? throw new BillingException(BillingErrorKind.Unavailable,
                "The billing system returned an incomplete subscription record.");

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}.", subscription.Id, customerId);
        return subscription;
    }

    /// <summary>
    /// Write failures whose outcome must be settled by finding the key again: the provider may have acted
    /// (transport failure, timeout, budget cancelled, 5xx, unreadable answer) or refused because the key is
    /// taken / in progress (4xx).
    /// </summary>
    private static bool IsUnsettledWrite(Exception ex) => ex is SdkConnectionException
        or ApiException
        or OperationCanceledException;

    // ---------------------------------------------------------------- my subscriptions

    public async Task<SubscriptionList> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken requestAborted)
    {
        using var budget = ReadBudget(requestAborted);
        var ct = budget.Token;

        MaxioModels.Customer? customer;
        try
        {
            customer = await FindCustomerAsync(subscriber.Reference, ct);
        }
        catch (Exception ex) when (ex is SdkException
                                   || (ex is OperationCanceledException && !requestAborted.IsCancellationRequested))
        {
            throw Translate(ex, "ReadCustomerByReference");
        }

        if (customer?.Id is not int customerId)
        {
            return new SubscriptionList(Array.Empty<SubscriptionSummary>());
        }

        IReadOnlyList<MaxioModels.SubscriptionResponse> rows;
        try
        {
            rows = await _client.Customers.ListCustomerSubscriptions(
                new CustomerRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkException
                                   || (ex is OperationCanceledException && !requestAborted.IsCancellationRequested))
        {
            throw Translate(ex, "ListCustomerSubscriptions");
        }

        var ownPrefix = subscriber.Reference + ":";
        var subscriptions = rows
            .Select(r => r.Subscription)
            .OfType<MaxioModels.Subscription>()
            .Where(s => BelongsToThisStore(s, ownPrefix))
            .Select(Map)
            .OrderByDescending(s => s.CreatedAt)
            .ToList();

        return new SubscriptionList(subscriptions);
    }

    /// <summary>
    /// Only subscriptions to plans of the configured family are this store's. When Maxio omits the product
    /// (new Catalog experience), fall back to the reference this app writes.
    /// </summary>
    private bool BelongsToThisStore(MaxioModels.Subscription subscription, string ownPrefix)
    {
        var familyHandle = subscription.Product?.ProductFamily?.Handle;
        if (familyHandle is not null)
        {
            return string.Equals(familyHandle, FamilyHandle, StringComparison.Ordinal);
        }

        return subscription.Reference?.StartsWith(ownPrefix, StringComparison.Ordinal) == true;
    }

    // ---------------------------------------------------------------- mapping

    private static SubscriptionSummary Map(MaxioModels.Subscription s)
    {
        var planHandle = s.Product?.Handle;
        if (planHandle is null && s.Reference is { } reference && reference.LastIndexOf(':') is var i and > 0)
        {
            planHandle = reference[(i + 1)..];
        }

        return new SubscriptionSummary(
            s.Id,
            s.Reference,
            s.State?.Value ?? "unknown",
            planHandle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit?.Value,
            NextBillingAt: s.CurrentPeriodEndsAt,
            NextAssessmentAt: s.NextAssessmentAt,
            ActivatedAt: s.ActivatedAt,
            CreatedAt: s.CreatedAt);
    }

    private static IReadOnlyList<string> CustomerErrors(MaxioModels.CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
            onListOfString: list => list,
            otherwise: _ => Array.Empty<string>());
    }

    // ---------------------------------------------------------------- budgets & error translation

    /// <summary>A read is bounded by the operation budget and stops when the caller hangs up.</summary>
    private CancellationTokenSource ReadBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(_settings.OperationBudget);
        return cts;
    }

    private BillingException Rejected(ApiException ex, string operation, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} rejected the request with {Status}: {Errors}",
            operation, (int)ex.StatusCode, string.Join("; ", errors));
        return new BillingException(BillingErrorKind.Rejected,
            "The billing system rejected the request.", ex, ex.StatusCode, errors);
    }

    private BillingException Misconfigured(ApiException ex, string operation, string message)
    {
        _logger.LogError(ex, "Maxio {Operation} failed with {Status}: billing configuration problem.", operation, (int)ex.StatusCode);
        return new BillingException(BillingErrorKind.Misconfigured, message, ex, ex.StatusCode);
    }

    private BillingException OutcomeUnknown(UnsettledWriteException ex, string operation)
    {
        _logger.LogError(ex, "Maxio {Operation}: write outcome unknown and the settling lookup failed.", operation);
        return new BillingException(BillingErrorKind.OutcomeUnknown,
            "The billing system did not confirm the request. It is safe to retry.", ex);
    }

    /// <summary>One ladder for every remaining SDK failure; messages are caller-safe.</summary>
    private BillingException Translate(Exception ex, string operation)
    {
        switch (ex)
        {
            case BillingException billing:
                return billing;

            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio {Operation} returned an unreadable body (status {Status}).", operation, (int)rde.StatusCode);
                return new BillingException(BillingErrorKind.Unavailable,
                    "The billing system returned a response that could not be processed.", rde, rde.StatusCode);

            case ApiException api when api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogError(api, "Maxio {Operation} refused our credentials ({Status}).", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.Misconfigured,
                    "The billing system is not available.", api, api.StatusCode);

            case ApiException api when api.StatusCode == HttpStatusCode.TooManyRequests:
                _logger.LogWarning(api, "Maxio {Operation} throttled the request (429).", operation);
                return new BillingException(BillingErrorKind.Unavailable,
                    "The billing system is busy; please try again shortly.", api, api.StatusCode);

            case ApiException api when (int)api.StatusCode is >= 400 and < 500:
                _logger.LogWarning(api, "Maxio {Operation} rejected the request ({Status}).", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.Rejected,
                    "The billing system rejected the request.", api, api.StatusCode);

            case ApiException api:
                _logger.LogError(api, "Maxio {Operation} failed with {Status}.", operation, (int)api.StatusCode);
                return new BillingException(BillingErrorKind.Unavailable,
                    "The billing system is not available.", api, api.StatusCode);

            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Maxio {Operation} did not answer within {Timeout}.", operation, timeout.Timeout);
                return new BillingException(BillingErrorKind.Unavailable, "The billing system did not answer in time.", timeout);

            case SdkConnectionException connection:
                _logger.LogError(connection, "Maxio {Operation} could not be reached.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing system could not be reached.", connection);

            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio {Operation}: credentials missing or not applicable.", operation);
                return new BillingException(BillingErrorKind.Misconfigured, "The billing system is not available.", auth);

            case OperationCanceledException canceled:
                _logger.LogError(canceled, "Maxio {Operation} exceeded the operation budget.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing system did not answer in time.", canceled);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed unexpectedly.", operation);
                return new BillingException(BillingErrorKind.Unavailable, "The billing system is not available.", ex);
        }
    }
}
