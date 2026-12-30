using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the billing system of record.
/// <list type="bullet">
/// <item>Every SDK call goes through <see cref="Send{T}"/>: a process-wide concurrency gate and one deadline
/// per API request (<see cref="MaxioSettings.OperationBudget"/>).</item>
/// <item>Every write goes through <see cref="Converge"/>, keyed on what the request is for, so a repeat, a race
/// or a dropped connection converges on Maxio's own record instead of writing twice.</item>
/// <item>Every SDK failure is translated, in <see cref="Translate"/>, into a caller-safe <see cref="BillingException"/>.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // Pages of the product-family product list (plans). PerPage is the documented maximum.
    internal const int PlanPageSize = 200;
    internal const int MaxPlanPages = 10;

    // PUT/DELETE are in the SDK's idempotent-retry list; a blind resend is replaced by Converge's re-read.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly MaxioRequestGate _gate;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Converge converge,
        MaxioRequestGate gate,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _gate = gate;
        _cache = cache;
        _logger = logger;
    }

    // ------------------------------------------------------------------------------------------------
    // Public operations
    // ------------------------------------------------------------------------------------------------

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
        Run("list-plans", isWrite: false, cancellationToken, LoadCatalogAsync);

    public Task<CustomerSubscription> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        var handle = NormalizeHandle(planHandle);

        return Run("subscribe", isWrite: true, cancellationToken, async ct =>
        {
            await RequireOfferedPlanAsync(handle, ct);
            var customer = await EnsureCustomerAsync(subscriber, ct);
            var customerId = customer.Id!.Value;
            var referencePrefix = $"{CustomerReferenceFor(subscriber)}:{handle}:";
            string? sentReference = null;

            var subscription = await _converge.Once(
                key: $"subscribe:{referencePrefix}",
                find: async c => FindLiveOnPlan(await ListSubscriptionsAsync(customerId, c), handle),
                write: async c =>
                {
                    // Deterministic from Maxio's own records, so concurrent callers send the same reference.
                    var existing = await ListSubscriptionsAsync(customerId, c);
                    var n = 1 + existing.Count(s => s.Reference is { } r && r.StartsWith(referencePrefix, StringComparison.Ordinal));
                    sentReference = referencePrefix + n;
                    var collectionMethod = await GetInvoiceCollectionMethodAsync(c);

                    var response = await Send(t => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    Reference = sentReference,
                                    // No card is captured in this flow: the shopper is invoiced rather than charged
                                    // automatically, so signup does not fail for want of a payment method.
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        },
                        cancellationToken: t), c);
                    _logger.LogInformation("Maxio subscription {SubscriptionId} created on plan {PlanHandle} for customer {CustomerId}",
                        response.Subscription?.Id, handle, customerId);
                    return RequireSubscription(response.Subscription, "create subscription");
                },
                findAfterFailure: async c =>
                {
                    // The reference embeds the customer's own reference, so a match is this shopper's subscription.
                    if (sentReference is not null && await FindSubscriptionByReferenceAsync(sentReference, c) is { } byReference
                        && IsLiveOnPlan(byReference, handle))
                    {
                        LogSettled("subscribe", sentReference);
                        return byReference;
                    }
                    var live = FindLiveOnPlan(await ListSubscriptionsAsync(customerId, c), handle);
                    if (live is not null) LogSettled("subscribe", referencePrefix);
                    return live;
                },
                cancellationToken: ct);

            return Map(subscription);
        });
    }

    public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);

        return Run<IReadOnlyList<CustomerSubscription>>("list-subscriptions", isWrite: false, cancellationToken, async ct =>
        {
            // A read never creates a customer: a shopper who never subscribed has no subscriptions.
            var customer = await FindCustomerAsync(CustomerReferenceFor(subscriber), ct);
            if (customer?.Id is not { } customerId)
                return Array.Empty<CustomerSubscription>();

            var subscriptions = await ListSubscriptionsAsync(customerId, ct);
            return subscriptions
                .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
                .Select(Map)
                .ToList();
        });
    }

    public Task<CustomerSubscription> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string newPlanHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        var handle = NormalizeHandle(newPlanHandle);

        return Run("switch-plan", isWrite: true, cancellationToken, async ct =>
        {
            var owned = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, ct);
            await RequireOfferedPlanAsync(handle, ct);

            var subscription = await _converge.Once(
                key: $"subscription:{subscriptionId}",
                find: async c =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, c);
                    return current.Product?.Handle == handle ? current : null;   // already on the target plan
                },
                write: async c =>
                {
                    if (!IsLive(owned.State))
                        throw new BillingException(BillingErrorKind.Conflict,
                            $"Subscription {subscriptionId} is {owned.State?.Value ?? "not active"} and cannot change plans.");

                    var response = await Send(t => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription
                                {
                                    ProductHandle = handle,
                                    ProductChangeDelayed = false,   // immediate product change
                                },
                            },
                        },
                        requestOptions: NoRetry,
                        cancellationToken: t), c);
                    var updated = RequireSubscription(response.Subscription, "switch plan");
                    _logger.LogInformation("Maxio subscription {SubscriptionId} switched to plan {PlanHandle}", subscriptionId, handle);

                    // Confirm the switch took effect rather than trusting the write blindly.
                    return updated.Product?.Handle == handle ? updated : await ReadSubscriptionAsync(subscriptionId, c);
                },
                cancellationToken: ct);

            if (subscription.Product?.Handle != handle)
                throw new BillingException(BillingErrorKind.Rejected,
                    $"The plan change for subscription {subscriptionId} was not applied by the billing system.");

            return Map(subscription);
        });
    }

    public Task<CustomerSubscription> CancelAsync(Subscriber subscriber, int subscriptionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);

        return Run("cancel", isWrite: true, cancellationToken, async ct =>
        {
            await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, ct);

            var subscription = await _converge.Once(
                key: $"subscription:{subscriptionId}",
                find: async c =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, c);
                    return IsEnded(current.State) ? current : null;   // already canceled: that is the success
                },
                write: async c =>
                {
                    // No schedule options: the subscription is canceled at once.
                    var response = await Send(t => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new CancellationRequest
                            {
                                Subscription = new CancellationOptions
                                {
                                    CancellationMessage = "Canceled by the shopper from eShopOnWeb.",
                                },
                            },
                        },
                        requestOptions: NoRetry,
                        cancellationToken: t), c);
                    _logger.LogInformation("Maxio subscription {SubscriptionId} canceled", subscriptionId);
                    var canceled = RequireSubscription(response.Subscription, "cancel subscription");
                    return IsEnded(canceled.State) ? canceled : await ReadSubscriptionAsync(subscriptionId, c);
                },
                cancellationToken: ct);

            if (!IsEnded(subscription.State))
                throw new BillingException(BillingErrorKind.Rejected,
                    $"The cancellation of subscription {subscriptionId} was not applied by the billing system.");

            return Map(subscription);
        });
    }

    // ------------------------------------------------------------------------------------------------
    // Catalog
    // ------------------------------------------------------------------------------------------------

    private async Task<SubscriptionPlanCatalog> LoadCatalogAsync(CancellationToken ct)
    {
        var cacheKey = $"maxio:plans:{_settings.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var truncated = true;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var currentPage = page;
            var items = await Send(t => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = currentPage,
                    PerPage = PlanPageSize,
                },
                cancellationToken: t), ct);

            foreach (var product in items.Select(i => i?.Product))
            {
                if (product?.Handle is not { Length: > 0 } productHandle || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(
                    productHandle,
                    product.Name ?? productHandle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
            {
                truncated = false;   // a short (or empty) page is the end of the list
                break;
            }
        }

        if (truncated)
            _logger.LogWarning("Maxio plan catalog for family {ProductFamily} exceeds {MaxPlans} products; returning a partial list",
                _settings.ProductFamilyHandle, MaxPlanPages * PlanPageSize);

        var catalog = new SubscriptionPlanCatalog(plans, truncated);
        _cache.Set(cacheKey, catalog, _settings.PlanCacheDuration);
        return catalog;
    }

    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await LoadCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
            return plan;

        throw catalog.Truncated
            ? new BillingException(BillingErrorKind.InvalidRequest,
                $"Plan '{handle}' could not be confirmed: the plan catalog is larger than this service reads.")
            : new BillingException(BillingErrorKind.InvalidRequest,
                $"Plan '{handle}' is not one of the available subscription plans.");
    }

    /// <summary>
    /// The invoice-based (non-automatic) collection method the site's architecture accepts: <c>remittance</c> on
    /// Relationship Invoicing sites, <c>invoice</c> on statement-based sites. Read from the site, cached.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        const string cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
            return cached;

        var site = await Send(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        var method = site.Site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    // ------------------------------------------------------------------------------------------------
    // Customer
    // ------------------------------------------------------------------------------------------------

    private async Task<Customer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var reference = CustomerReferenceFor(subscriber);
        return await _converge.Once(
            key: $"customer:{reference}",
            find: c => FindCustomerAsync(reference, c),
            write: async c =>
            {
                var (firstName, lastName) = NamesFor(subscriber);
                var response = await Send(t => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = subscriber.Email,
                                Reference = reference,
                            },
                        },
                    },
                    cancellationToken: t), c);
                _logger.LogInformation("Maxio customer {CustomerId} created for reference {CustomerReference}",
                    response.Customer.Id, reference);
                return response.Customer.Id is null
                    ? throw new BillingException(BillingErrorKind.Unavailable, "The billing system returned a customer without an id.")
                    : response.Customer;
            },
            cancellationToken: ct);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Send(t => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: t), ct);

            // Match on the key we sent, never on whatever came back.
            return response.Customer is { Id: not null } customer
                   && string.Equals(customer.Reference, reference, StringComparison.Ordinal)
                ? customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;   // no customer holds this reference
        }
    }

    /// <summary>
    /// The Maxio customer reference standing for an eShopOnWeb user: stable for the user's lifetime, unique per
    /// user name, and free of personal data (a hash of the normalized user name).
    /// </summary>
    internal static string CustomerReferenceFor(Subscriber subscriber)
    {
        var normalized = subscriber.UserName.Trim().ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static (string FirstName, string LastName) NamesFor(Subscriber subscriber)
    {
        var source = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email;
        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Title(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        return parts.Length >= 2
            ? (Title(parts[0]), Title(string.Join(' ', parts.Skip(1))))
            : (Title(parts.FirstOrDefault() ?? "eShop"), "Shopper");
    }

    // ------------------------------------------------------------------------------------------------
    // Subscriptions
    // ------------------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await Send(t => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: t), ct);
        return items.Select(i => i?.Subscription).OfType<Subscription>().Where(s => s.Id is not null).ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Send(t => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: t), ct);
        return RequireSubscription(response.Subscription, "read subscription");
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Send(t => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: t), ct);
            return response.Subscription is { Id: not null } s && string.Equals(s.Reference, reference, StringComparison.Ordinal)
                ? s
                : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;   // 404: no subscription holds this reference
        }
    }

    /// <summary>
    /// The subscription must be one of the caller's own (listed for the customer their identity maps to);
    /// anything else is reported as not found, so other shoppers' ids are not disclosed.
    /// </summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReferenceFor(subscriber), ct);
        if (customer?.Id is { } customerId)
        {
            var owned = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
                return owned;
        }
        throw new BillingException(BillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions
            .Where(s => IsLiveOnPlan(s, handle))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

    private static bool IsLiveOnPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) && IsLive(s.State);

    /// <summary>
    /// Whether the subscription still holds its plan. Every state except the terminal ones counts — including
    /// states this SDK version does not know, so an unrecognised state never leads to a duplicate subscription.
    /// </summary>
    internal static bool IsLive(SubscriptionState? state) => state is not null && !IsEnded(state) && state != SubscriptionState.FailedToCreate;

    internal static bool IsEnded(SubscriptionState? state) =>
        state is not null && (state == SubscriptionState.Canceled || state == SubscriptionState.Expired);

    private static Subscription RequireSubscription(Subscription? subscription, string operation) =>
        subscription is { Id: not null }
            ? subscription
            : throw new BillingException(BillingErrorKind.Unavailable, $"The billing system returned no subscription for '{operation}'.");

    internal static CustomerSubscription Map(Subscription s) => new(
        Id: s.Id!.Value,
        State: s.State?.Value ?? "unknown",
        IsActive: s.State is not null && s.State == SubscriptionState.Active,
        PlanHandle: s.Product?.Handle,
        PlanName: s.Product?.Name,
        PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Currency: s.Currency,
        NextBillingAt: IsEnded(s.State) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt: s.CanceledAt,
        CreatedAt: s.CreatedAt);

    private static string NormalizeHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle)
            ? throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.")
            : handle.Trim();

    private void LogSettled(string operation, string key) =>
        _logger.LogInformation("Maxio {Operation} for {Key} settled by re-reading the provider's record", operation, key);

    // ------------------------------------------------------------------------------------------------
    // Call plumbing: gate, budget, translation
    // ------------------------------------------------------------------------------------------------

    private Task<T> Send<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) => _gate.Run(call, ct);

    /// <summary>
    /// The one boundary every operation runs through. Reads are bounded by the budget and the caller's
    /// abort; writes by the budget alone, so a caller hanging up never cuts a write Maxio may be carrying out.
    /// </summary>
    private async Task<T> Run<T>(string operation, bool isWrite, CancellationToken callerToken,
        Func<CancellationToken, Task<T>> body)
    {
        using var budget = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_settings.OperationBudget);

        try
        {
            return await body(budget.Token);
        }
        catch (BillingException ex)
        {
            Log(operation, ex);
            throw;
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested || isWrite)
        {
            var translated = isWrite
                ? new BillingException(BillingErrorKind.OutcomeUnknown,
                    "The billing system did not confirm the request in time. Retrying the same request is safe.", innerException: ex)
                : new BillingException(BillingErrorKind.Unavailable, "The billing system did not answer in time.", innerException: ex);
            Log(operation, translated);
            throw translated;
        }
        catch (SdkException ex)
        {
            var translated = Translate(ex, isWrite);
            Log(operation, translated);
            throw translated;
        }
    }

    private void Log(string operation, BillingException ex)
    {
        switch (ex.Kind)
        {
            case BillingErrorKind.Unavailable:
            case BillingErrorKind.OutcomeUnknown:
                _logger.LogError(ex.InnerException, "Maxio {Operation} failed ({Kind}, provider status {ProviderStatus}): {Message} {Details}",
                    operation, ex.Kind, ex.ProviderStatusCode, ex.Message, ex.Details);
                break;
            case BillingErrorKind.Rejected:
                _logger.LogWarning("Maxio {Operation} refused (provider status {ProviderStatus}): {Message} {Details}",
                    operation, ex.ProviderStatusCode, ex.Message, ex.Details);
                break;
            default:
                _logger.LogInformation("Maxio {Operation} not performed ({Kind}): {Message}", operation, ex.Kind, ex.Message);
                break;
        }
    }

    /// <summary>
    /// One mapping from every SDK failure to <see cref="BillingException"/>. Typed error bodies are read here,
    /// where their concrete type is known; nothing SDK-specific (type names, URLs) reaches the message.
    /// </summary>
    internal static BillingException Translate(SdkException exception, bool isWrite)
    {
        switch (exception)
        {
            case ApiException<CreateCustomerError> e:
                return FromStatus(e, e.Error.Match(
                    onCustomerErrorResponseModel: m => m.Errors is null
                        ? Array.Empty<string>()
                        : m.Errors.Match<IReadOnlyList<string>>(
                            onCustomerError: c => c.Customer is null ? Array.Empty<string>() : new[] { c.Customer },
                            onListOfString: l => l,
                            otherwise: _ => Array.Empty<string>()),
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<CreateSubscriptionError> e:
                return FromStatus(e, e.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>()));

            case ApiException<UpdateSubscriptionError> e:
                return FromStatus(e, e.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>()));

            case ApiException<CancelSubscriptionError> e:
                return FromStatus(e, e.Error.Match(
                    onCancelSubscriptionErrorResponse: u => u.Match<IReadOnlyList<string>>(
                        onErrorListResponseModel: m => m.Errors,
                        onSingleErrorResponseModel: s => new[] { s.Error },
                        otherwise: _ => Array.Empty<string>()),
                    onNoContent: _ => Array.Empty<string>(),
                    otherwise: _ => Array.Empty<string>()));

            case ApiException<ListProductsForProductFamilyError> e when e.StatusCode == HttpStatusCode.NotFound:
                // Our configuration names a family the site does not have — not the caller's fault.
                return new BillingException(BillingErrorKind.Unavailable,
                    "The subscription plan catalog is not available.", providerStatusCode: 404, innerException: e);

            case ResponseDeserializationException e when (int)e.StatusCode is >= 200 and < 300:
                return isWrite
                    ? new BillingException(BillingErrorKind.OutcomeUnknown,
                        "The billing system's answer could not be read. Retrying the same request is safe.", providerStatusCode: (int)e.StatusCode, innerException: e)
                    : new BillingException(BillingErrorKind.Unavailable,
                        "The billing system's answer could not be read.", providerStatusCode: (int)e.StatusCode, innerException: e);

            case ApiException e:   // Case B (RawError), unreadable error bodies, and any status not handled above
                return FromStatus(e, Array.Empty<string>());

            case SdkConnectionException e:   // includes SdkTimeoutException
                return isWrite
                    ? new BillingException(BillingErrorKind.OutcomeUnknown,
                        "The billing system could not be reached to confirm the request. Retrying the same request is safe.", innerException: e)
                    : new BillingException(BillingErrorKind.Unavailable, "The billing system could not be reached.", innerException: e);

            case AuthSchemeException e:
                return new BillingException(BillingErrorKind.Unavailable, "The billing system credentials are not configured.", innerException: e);

            default:
                return new BillingException(BillingErrorKind.Unavailable, "The billing system request failed.", innerException: exception);
        }
    }

    private static BillingException FromStatus(ApiException e, IReadOnlyList<string> details)
    {
        var status = (int)e.StatusCode;
        return status switch
        {
            // Our credentials or our quota — the caller did nothing wrong.
            401 or 403 => new BillingException(BillingErrorKind.Unavailable, "The billing system rejected this service's credentials.", null, status, e),
            429 => new BillingException(BillingErrorKind.Unavailable, "The billing system is busy; try again shortly.", null, status, e),
            404 => new BillingException(BillingErrorKind.NotFound, "The billing record was not found.", details, status, e),
            >= 400 and < 500 => new BillingException(BillingErrorKind.Rejected,
                details.Count > 0 ? "The billing system refused the request: " + string.Join(" ", details) : "The billing system refused the request.",
                details, status, e),
            _ => new BillingException(BillingErrorKind.Unavailable, "The billing system is unavailable.", null, status, e),
        };
    }
}
