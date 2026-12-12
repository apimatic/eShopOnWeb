using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing.
/// <list type="bullet">
/// <item>Customer key: the caller's normalized user name, sent as the Maxio customer <c>reference</c>
/// (Maxio allows one customer per reference).</item>
/// <item>Subscription key: one subscription per (user, product family), sent as the subscription <c>reference</c>
/// and found again with <c>FindSubscription</c>.</item>
/// <item>Every API request's Maxio calls share one time budget (<see cref="MaxioSettings.RequestBudget"/>).</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int PageSize = 200;   // provider maximum per_page
    internal const int MaxPages = 5;     // hard cap for every page walk

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedConverger _converger;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly MaxioSettings _settings;
    private readonly string _familyHandle;
    private volatile MaxioModels.Enums.CollectionMethod? _invoiceCollectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        KeyedConverger converger,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converger = converger;
        _cache = cache;
        _logger = logger;
        _settings = settings.Value;
        _familyHandle = _settings.ProductFamilyHandle!.Trim();
    }

    // ------------------------------------------------------------------ public surface

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        BoundedAsync("ListPlans", GetCatalogAsync, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle)
    {
        var identity = NormalizeIdentity(userName);
        var handle = planHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
            throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.");

        // A write: runs on the budget alone, never on the caller's abort token, so a client that hangs up cannot
        // cut a write the provider may already be carrying out. Its repeat converges on the same record.
        return BoundedAsync("Subscribe", ct => SubscribeCoreAsync(identity, handle, ct), CancellationToken.None);
    }

    public Task<SubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        var identity = NormalizeIdentity(userName);
        return BoundedAsync("ListMySubscriptions", ct => GetSubscriptionsCoreAsync(identity, ct), cancellationToken);
    }

    // ------------------------------------------------------------------ plans

    private async Task<SubscriptionPlanCatalog> GetCatalogAsync(CancellationToken ct)
    {
        var cacheKey = "maxio:plans:" + _familyHandle;
        if (_cache.TryGetValue(cacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(r => r?.Product))
            {
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard));
            }

            if (products.Count < PageSize)
            {
                complete = true;
                break;
            }
        }

        var catalog = new SubscriptionPlanCatalog(plans, complete);
        if (complete && _settings.PlanCatalogCacheDuration > TimeSpan.Zero)
            _cache.Set(cacheKey, catalog, _settings.PlanCatalogCacheDuration);
        else if (!complete)
            _logger.LogWarning("Plan catalog read stopped at the {MaxPages}-page cap; returning a partial list", MaxPages);

        return catalog;
    }

    // ------------------------------------------------------------------ subscribe

    private async Task<SubscribeResult> SubscribeCoreAsync(string identity, string planHandle, CancellationToken ct)
    {
        // Invariant: the handle must be one this application offers (a product of the configured family).
        var catalog = await GetCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            if (!catalog.IsComplete)
                throw new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The plan catalog could not be read completely, so the requested plan cannot be verified.");
            throw new BillingException(BillingErrorKind.InvalidRequest, $"Plan '{planHandle}' is not offered.");
        }

        // This API captures no card. A plan configured to require one cannot be subscribed to here.
        if (plan.RequiresPaymentMethod == true)
            throw new BillingException(BillingErrorKind.InvalidRequest,
                $"Plan '{planHandle}' requires a payment method, which this API does not collect.");

        var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
        var customerId = await EnsureCustomerAsync(identity, ct);

        var reference = SubscriptionReference(identity, _familyHandle);
        var (subscription, created) = await _converger.OnceAsync(
            "subscription:" + reference,
            c => FindSubscriptionAsync(reference, c),
            c => CreateSubscriptionAsync(customerId, planHandle, reference, collectionMethod, c),
            IsAmbiguousWrite,
            "CreateSubscription",
            ct);

        var summary = ToSummary(subscription)
            ?? throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The billing provider returned a subscription without an id.");

        // One subscription per user per product family: a request for a different plan than the one already held
        // was not carried out, so it is a genuine conflict (plan changes are not part of this capability).
        if (summary.PlanHandle is not null && !string.Equals(summary.PlanHandle, planHandle, StringComparison.Ordinal))
        {
            throw new BillingException(BillingErrorKind.Conflict,
                $"You already have a subscription to plan '{summary.PlanHandle}'. Changing plans is not supported.");
        }

        _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerId} {Outcome} (state {State})",
            summary.Id, customerId, created ? "created" : "already existed", summary.State);
        return new SubscribeResult(summary, created);
    }

    private async Task<int> EnsureCustomerAsync(string identity, CancellationToken ct)
    {
        var (customer, created) = await _converger.OnceAsync(
            "customer:" + identity,
            c => FindCustomerAsync(identity, c),
            c => CreateCustomerAsync(identity, c),
            IsAmbiguousWrite,
            "CreateCustomer",
            ct);

        if (customer.Id is not { } id)
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The billing provider returned a customer without an id.");

        if (created)
            _logger.LogInformation("Created billing customer {CustomerId}", id);
        return id;
    }

    private async Task<MaxioModels.Customer?> FindCustomerAsync(string identity, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = identity },
                cancellationToken: ct);
            var customer = response.Customer;
            // A match must carry the key we look up by; anything else is not ours.
            return customer is not null && string.Equals(customer.Reference, identity, StringComparison.OrdinalIgnoreCase)
                ? customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioModels.Customer> CreateCustomerAsync(string identity, CancellationToken ct)
    {
        var (firstName, lastName) = NamesFromIdentity(identity);
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new MaxioModels.CreateCustomerRequest
                {
                    Customer = new MaxioModels.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = identity,
                        Reference = identity,
                    },
                },
            },
            cancellationToken: ct);
        return response.Customer;
    }

    private async Task<MaxioModels.Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            var subscription = response.Subscription;
            return subscription is not null && string.Equals(subscription.Reference, reference, StringComparison.Ordinal)
                ? subscription
                : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _) || ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// No card is captured, so subscriptions are invoice-collected (the customer pays issued invoices) instead of
    /// charged automatically. The valid value depends on the site's architecture: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites. Read once per process.
    /// </summary>
    private async Task<MaxioModels.Enums.CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_invoiceCollectionMethod is { } known)
            return known;

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        MaxioModels.Enums.CollectionMethod method;
        if (site?.RelationshipInvoicingEnabled == false)
        {
            method = MaxioModels.Enums.CollectionMethod.Invoice;
        }
        else
        {
            if (site?.RelationshipInvoicingEnabled is null)
                _logger.LogWarning("Maxio site did not report relationship_invoicing_enabled; assuming Relationship Invoicing");
            method = MaxioModels.Enums.CollectionMethod.Remittance;
        }

        _invoiceCollectionMethod = method;
        return method;
    }

    private async Task<MaxioModels.Subscription> CreateSubscriptionAsync(
        int customerId, string planHandle, string reference, MaxioModels.Enums.CollectionMethod collectionMethod,
        CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new MaxioModels.CreateSubscriptionRequest
                {
                    Subscription = new MaxioModels.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: ct);

        // A 2xx without a subscription body is not a confirmation: settle it by looking the reference up.
        return response.Subscription ?? throw new UnconfirmedWriteException();
    }

    // ------------------------------------------------------------------ my subscriptions

    private async Task<SubscriptionList> GetSubscriptionsCoreAsync(string identity, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(identity, ct);
        if (customer?.Id is not { } customerId)
            return new SubscriptionList(Array.Empty<SubscriptionSummary>(), true);

        var results = new List<SubscriptionSummary>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var rows = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize },
                cancellationToken: ct);

            foreach (var subscription in rows.Select(r => r?.Subscription))
            {
                // Re-check the filter in code: a row that is not provably this customer's is never shown.
                if (subscription?.Customer?.Id != customerId)
                    continue;
                if (ToSummary(subscription) is { } summary)
                    results.Add(summary);
            }

            if (rows.Count < PageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
            _logger.LogWarning("Subscription list for customer {CustomerId} stopped at the {MaxPages}-page cap", customerId, MaxPages);
        return new SubscriptionList(results, complete);
    }

    // ------------------------------------------------------------------ helpers

    private static SubscriptionSummary? ToSummary(MaxioModels.Subscription subscription)
    {
        if (subscription.Id is not { } id)
            return null;

        var product = subscription.Product;
        return new SubscriptionSummary(
            id,
            subscription.State?.Value,
            product?.Handle,
            product?.Name,
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            product?.Interval,
            product?.IntervalUnit?.Value,
            subscription.CurrentPeriodEndsAt,   // end of the current period = next scheduled charge
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.CanceledAt);
    }

    /// <summary>User names are e-mail addresses compared case-insensitively by Identity; normalize so
    /// "DemoUser@x" and "demouser@x" are one billing customer.</summary>
    internal static string NormalizeIdentity(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new BillingException(BillingErrorKind.InvalidRequest, "The caller has no user name.");
        return userName.Trim().ToLowerInvariant();
    }

    /// <summary>Deterministic subscription reference for (user, product family): a pure function of the two, with
    /// no time or random component, so every repeat of the request carries the same key.</summary>
    internal static string SubscriptionReference(string identity, string familyHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity + "\n" + familyHandle));
        return "eshop-sub-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    internal static (string FirstName, string LastName) NamesFromIdentity(string identity)
    {
        var local = identity.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Title(string s) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);
        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (Title(parts[0]), "Customer"),
            _ => (Title(parts[0]), Title(string.Join(' ', parts.Skip(1)))),
        };
    }

    /// <summary>A write failure after which the record may exist anyway: re-find before reporting it.</summary>
    private static bool IsAmbiguousWrite(Exception ex) =>
        ex is ApiException                // any answered refusal ("taken", in progress) or an unreadable answer
        || ex is SdkConnectionException   // includes SdkTimeoutException: sent, outcome unknown
        || ex is UnconfirmedWriteException;

    private async Task<T> BoundedAsync<T>(string operation, Func<CancellationToken, Task<T>> work, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_settings.RequestBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Operation}: Maxio time budget of {Budget} exhausted", operation, _settings.RequestBudget);
            throw new BillingException(BillingErrorKind.ProviderTimeout,
                "The billing provider did not answer in time. Repeating the same request is safe.", innerException: ex);
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
        catch (UnconfirmedWriteException ex)
        {
            _logger.LogError("{Operation}: provider acknowledged a write without returning the record, and it could not be found", operation);
            throw new BillingException(BillingErrorKind.ProviderTimeout,
                "The billing provider did not confirm the request. Repeating the same request is safe.", innerException: ex);
        }
    }

    /// <summary>The one place SDK failures become <see cref="BillingException"/>s. Typed error bodies are read here,
    /// where their concrete types are known.</summary>
    private BillingException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onCustomerErrorResponse1: body => body.Errors?.Match(
                        onCustomerError: ce => ce.Customer is null ? Array.Empty<string>() : new[] { ce.Customer },
                        onListOfString: list => list,
                        otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<CreateSubscriptionError> e:
                return FromStatus(operation, e, e.Error.Match(
                    onErrorListResponse1: body => body.Errors,
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<ListProductsForProductFamilyError> e when e.StatusCode == HttpStatusCode.NotFound:
                _logger.LogError(e, "{Operation}: the configured product family (Maxio:ProductFamilyHandle) was not found", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The subscription plan catalog is not available.", (int)e.StatusCode, innerException: e);

            case ResponseDeserializationException e when (int)e.StatusCode is >= 200 and < 300:
                _logger.LogError(e, "{Operation}: Maxio returned a {Status} body that could not be read", operation, (int)e.StatusCode);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed. Repeating the same request is safe.",
                    (int)e.StatusCode, innerException: e);

            case ApiException e:
                return FromStatus(operation, e, Array.Empty<string>());

            case SdkTimeoutException e:
                _logger.LogWarning(e, "{Operation}: Maxio did not answer within {Timeout}", operation, e.Timeout);
                return new BillingException(BillingErrorKind.ProviderTimeout,
                    "The billing provider did not answer in time. Repeating the same request is safe.", innerException: e);

            case SdkConnectionException e:
                _logger.LogWarning(e, "{Operation}: Maxio could not be reached", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider could not be reached. Repeating the same request is safe.", innerException: e);

            case AuthSchemeException e:
                _logger.LogError(e, "{Operation}: Maxio credentials are missing or could not be applied", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is not available.", innerException: e);

            default:
                _logger.LogError(ex, "{Operation}: unexpected Maxio SDK failure", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is not available.", innerException: ex);
        }
    }

    private BillingException FromStatus(string operation, ApiException e, IReadOnlyList<string> providerErrors)
    {
        var status = (int)e.StatusCode;
        switch (status)
        {
            case 401 or 403:
                _logger.LogError(e, "{Operation}: Maxio rejected our credentials ({Status})", operation, status);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is not available.", status, innerException: e);
            case 429:
                _logger.LogWarning(e, "{Operation}: Maxio rate limit reached", operation);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is temporarily unavailable. Try again shortly.", status, innerException: e);
            case >= 400 and < 500:
                _logger.LogWarning(e, "{Operation}: Maxio refused the request ({Status}): {ProviderErrors}",
                    operation, status, string.Join("; ", providerErrors));
                return new BillingException(BillingErrorKind.ProviderRejected,
                    "The billing provider rejected the request.", status, providerErrors, e);
            default:
                _logger.LogError(e, "{Operation}: Maxio failed ({Status})", operation, status);
                return new BillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider is not available.", status, innerException: e);
        }
    }

    /// <summary>A write answered 2xx without the created record.</summary>
    private sealed class UnconfirmedWriteException : Exception
    {
        public UnconfirmedWriteException() : base("The provider acknowledged the write without returning the record.") { }
    }
}
