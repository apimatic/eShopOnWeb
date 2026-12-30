using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the billing system of record.
/// No local copy of customers or subscriptions is kept: reads go to Maxio, and every write is settled against
/// Maxio's own record through <see cref="Converge"/> (find by key → write → on refusal / unknown outcome, find again).
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int PageSize = 200;      // Maxio's per_page maximum
    internal const int MaxPages = 5;        // hard page cap per list walk (backstop against a non-terminating listing)
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(60);

    // Subscription states (doc "Live States") that mean the shopper holds the plan.
    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Active.Value,
        SubscriptionState.Trialing.Value,
        SubscriptionState.Assessing.Value,
        SubscriptionState.Pending.Value,
        SubscriptionState.Paused.Value,
    };

    // End-of-life states in which a subscription is already "no longer active": cancel is a no-op success, switch is refused.
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Canceled.Value,
        SubscriptionState.Expired.Value,
        SubscriptionState.FailedToCreate.Value,
        SubscriptionState.TrialEnded.Value,
    };

    // Writes are never resent by the SDK: an ambiguous write is settled by re-reading Maxio instead.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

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

    // ------------------------------------------------------------------------------------------------ public API

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default) =>
        ReadAsync("list-plans", ct => GetPlansAsync(ct), cancellationToken);

    public Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default) =>
        ReadAsync("list-subscriptions", async ct =>
        {
            // A GET never creates a customer: a shopper who never subscribed simply has none.
            var customerId = await FindCustomerIdAsync(customer.Reference, ct);
            if (customerId is null)
                return new CustomerSubscriptionList(Array.Empty<CustomerSubscription>(), false);

            var page = await ListCustomerSubscriptionsAsync(customerId.Value, ct);
            if (page.IsTruncated)
                _logger.LogWarning("Maxio subscription list for customer {CustomerId} was capped at {MaxItems} items", customerId, PageSize * MaxPages);

            var items = page.Items
                .Where(s => s.Customer?.Id == customerId)
                .Select(Map)
                .OfType<CustomerSubscription>()
                .ToList();
            return new CustomerSubscriptionList(items, page.IsTruncated);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default) =>
        WriteAsync("subscribe", async ct =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
            var customerId = await EnsureCustomerAsync(customer, ct);

            string? sentReference = null;
            var existingCount = 0;

            async Task<Subscription?> FindLive(CancellationToken token)
            {
                if (sentReference is not null && await FindSubscriptionByReferenceAsync(sentReference, token) is { } byReference
                    && byReference.Customer?.Id == customerId
                    && byReference.Product?.Handle == plan.Handle
                    && IsLive(byReference))
                {
                    return byReference;
                }

                var page = await ListCustomerSubscriptionsAsync(customerId, token);
                var mine = page.Items.Where(s => s.Customer?.Id == customerId).ToList();
                var live = mine.FirstOrDefault(s => s.Product?.Handle == plan.Handle && IsLive(s));
                if (live is not null)
                    return live;
                if (page.IsTruncated)
                    throw new BillingProviderException("The subscription list is too long to verify; try again later.", BillingFailureKind.Unavailable);
                existingCount = mine.Count;
                return null;
            }

            async Task<Subscription> Create(CancellationToken token)
            {
                // Deterministic per (shopper, plan, number of subscriptions they held): concurrent identical requests
                // send the same reference, while a re-subscribe after a cancel gets a fresh one.
                sentReference = $"{customer.Reference}:{plan.Handle}:{existingCount}";
                var response = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = sentReference,
                                // Shoppers subscribe without card capture: bill by invoice instead of charging a card on file.
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    WriteOnce,
                    token);
                return response.Subscription ?? throw new UnreadableWriteResultException("CreateSubscription");
            }

            var result = await _converge.OnceAsync($"subscribe:{customerId}:{plan.Handle}", FindLive, Create, IsAmbiguousOrRefused, ct);
            LogWrite("subscribe", $"customer {customerId}, plan {plan.Handle}", result.Outcome, result.Value.Id);
            return new SubscribeResult(MapOrThrow(result.Value), result.Outcome == ConvergeOutcome.Written);
        });

    public Task<CustomerSubscription> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default) =>
        WriteAsync("switch-plan", async ct =>
        {
            var plan = await RequireOfferedPlanAsync(newPlanHandle, ct);
            var owned = await RequireOwnedSubscriptionAsync(customer, subscriptionId, ct);

            if (owned.Product?.Handle != plan.Handle && owned.State is { } state && EndedStates.Contains(state.Value))
                throw new BillingConflictException($"Subscription {subscriptionId} is {state.Value}; only a current subscription can switch plans.");

            async Task<Subscription?> FindOnTarget(CancellationToken token)
            {
                var current = await ReadSubscriptionAsync(subscriptionId, token);
                return current?.Product?.Handle == plan.Handle ? current : null;
            }

            async Task<Subscription> Switch(CancellationToken token)
            {
                // Immediate product change; the new price applies from the next period (no charge now, no card needed).
                var response = await _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    },
                    WriteOnce,
                    token);
                return response.Subscription ?? throw new UnreadableWriteResultException("UpdateSubscription");
            }

            var result = await _converge.OnceAsync($"subscription:{subscriptionId}", FindOnTarget, Switch, IsAmbiguousOrRefused, ct);
            LogWrite("switch-plan", $"subscription {subscriptionId} -> {plan.Handle}", result.Outcome, result.Value.Id);
            return MapOrThrow(result.Value);
        });

    public Task<CustomerSubscription> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken = default) =>
        WriteAsync("cancel", async ct =>
        {
            await RequireOwnedSubscriptionAsync(customer, subscriptionId, ct);

            async Task<Subscription?> FindEnded(CancellationToken token)
            {
                var current = await ReadSubscriptionAsync(subscriptionId, token);
                return current?.State is { } state && EndedStates.Contains(state.Value) ? current : null;
            }

            async Task<Subscription> Cancel(CancellationToken token)
            {
                // No body: an immediate cancellation (scheduling options need a site feature and are never sent).
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    WriteOnce,
                    token);
                return response.Subscription ?? throw new UnreadableWriteResultException("CancelSubscription");
            }

            var result = await _converge.OnceAsync($"subscription:{subscriptionId}", FindEnded, Cancel, IsAmbiguousOrRefused, ct);
            LogWrite("cancel", $"subscription {subscriptionId}", result.Outcome, result.Value.Id);
            return MapOrThrow(result.Value);
        });

    // ------------------------------------------------------------------------------------------------ building blocks

    private async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken ct)
    {
        var cacheKey = $"maxio:plans:{_settings.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out SubscriptionPlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(p => p.Product))
            {
                if (product.Id is not { } id || string.IsNullOrEmpty(product.Handle) || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(
                    id,
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    (product.PriceInCents ?? 0) / 100m,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < PageSize)
            {
                truncated = false;
                break;
            }
        }

        if (truncated)
            _logger.LogWarning("Maxio product list for family {ProductFamily} was capped at {MaxItems} items", _settings.ProductFamilyHandle, PageSize * MaxPages);

        var catalog = new SubscriptionPlanCatalog(plans, truncated);
        if (!truncated)
            _cache.Set(cacheKey, catalog, PlanCacheDuration);
        return catalog;
    }

    /// <summary>
    /// The invoice-based payment collection method valid for this site's architecture: <c>remittance</c> on
    /// Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites. Without a card on file, a
    /// subscription on automatic collection is refused when its signup charges a balance.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        const string cacheKey = "maxio:site:invoice-collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
            return cached;

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    /// <summary>Invariant: a plan handle the caller supplies must be one the configured family offers.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingValidationException("A plan handle is required.");

        var catalog = await GetPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is not null)
            return plan;
        if (catalog.IsTruncated)
            throw new BillingProviderException("The plan list is too long to verify the requested plan; try again later.", BillingFailureKind.Unavailable);
        throw new BillingValidationException($"'{planHandle}' is not an available subscription plan.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, reference, StringComparison.Ordinal) ? customer.Id : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>Find-or-create the Maxio customer for the shopper; the customer reference is the idempotency key.</summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CancellationToken ct)
    {
        async Task<CustomerBox?> Find(CancellationToken token) =>
            await FindCustomerIdAsync(customer.Reference, token) is { } id ? new CustomerBox(id) : null;

        async Task<CustomerBox> Create(CancellationToken token)
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                WriteOnce,
                token);
            return response.Customer.Id is { } id ? new CustomerBox(id) : throw new UnreadableWriteResultException("CreateCustomer");
        }

        var result = await _converge.OnceAsync($"customer:{customer.Reference}", Find, Create, IsAmbiguousOrRefused, ct);
        if (result.Outcome != ConvergeOutcome.FoundExisting)
            LogWrite("ensure-customer", $"reference #{Fingerprint(customer.Reference)}", result.Outcome, result.Value.Id);
        return result.Value.Id;
    }

    /// <summary>Invariant: a subscription id the caller supplies must be one of the caller's own subscriptions.</summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(BillingCustomer customer, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(customer.Reference, ct)
            ?? throw new BillingNotFoundException($"Subscription {subscriptionId} was not found.");

        var page = await ListCustomerSubscriptionsAsync(customerId, ct);
        var owned = page.Items.FirstOrDefault(s => s.Id == subscriptionId && s.Customer?.Id == customerId);
        if (owned is not null)
            return owned;
        if (page.IsTruncated)
            throw new BillingProviderException("The subscription list is too long to verify ownership; try again later.", BillingFailureKind.Unavailable);
        throw new BillingNotFoundException($"Subscription {subscriptionId} was not found.");
    }

    private async Task<(IReadOnlyList<Subscription> Items, bool IsTruncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            items.AddRange(batch.Select(r => r.Subscription).OfType<Subscription>());
            if (batch.Count < PageSize)
                return (items, false);
        }
        return (items, true);
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
            var subscription = response.Subscription;
            return subscription is not null && string.Equals(subscription.Reference, reference, StringComparison.Ordinal) ? subscription : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------ mapping

    private static bool IsLive(Subscription subscription) =>
        subscription.State is { } state && LiveStates.Contains(state.Value);

    internal static CustomerSubscription? Map(Subscription subscription)
    {
        if (subscription.Id is not { } id)
            return null;

        var state = subscription.State?.Value ?? "unknown";
        var live = LiveStates.Contains(state);
        return new CustomerSubscription(
            id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents is { } cents ? cents / 100m : null,
            subscription.Currency,
            state,
            live,
            // current_period_ends_at is when the next regularly scheduled charge occurs; only meaningful while live.
            live ? subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt : null,
            subscription.CanceledAt,
            subscription.CreatedAt);
    }

    private static CustomerSubscription MapOrThrow(Subscription subscription) =>
        Map(subscription) ?? throw new UnreadableWriteResultException("subscription without an id");

    // ------------------------------------------------------------------------------------------------ budgets + errors

    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> work, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(_settings.ReadBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (Exception ex) when (Translatable(ex, callerToken))
        {
            throw Translate(operation, ex);
        }
    }

    /// <summary>
    /// Writes run on their own budget, deliberately NOT tied to the caller's connection: a caller that hangs up must
    /// not cut a write Maxio may already be carrying out; its retry then finds the record.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<CancellationToken, Task<T>> work)
    {
        using var budget = new CancellationTokenSource(_settings.WriteBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (Exception ex) when (Translatable(ex, CancellationToken.None))
        {
            throw Translate(operation, ex);
        }
    }

    private static bool Translatable(Exception ex, CancellationToken callerToken) =>
        ex is SdkException or UnreadableWriteResultException
        || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    /// <summary>A write failure whose outcome Maxio's record must settle (refused, unknown, or unreadable).</summary>
    private static bool IsAmbiguousOrRefused(Exception ex) => ex switch
    {
        SdkConnectionException => true,                     // includes SdkTimeoutException: it may have landed
        ResponseDeserializationException => true,           // answered, but unreadable: may have landed
        ApiException { StatusCode: var s } when (int)s >= 400 && (int)s < 500 => true, // exists / taken / in progress
        UnreadableWriteResultException => true,
        OperationCanceledException => true,                 // the write budget ran out mid-call
        _ => false,
    };

    /// <summary>The one place an SDK failure becomes a caller-safe <see cref="BillingException"/>.</summary>
    private BillingException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case BillingException billing:
                return billing;

            case ApiException api when api is not ResponseDeserializationException:
            {
                var status = (int)api.StatusCode;
                var detail = ProviderMessages(api);
                _logger.LogError(ex, "Maxio {Operation} failed with HTTP {Status}: {Detail}", operation, status, detail ?? "(no readable detail)");
                return status switch
                {
                    401 or 403 => new BillingProviderException("The billing provider is unavailable.", BillingFailureKind.Misconfigured, status, ex),
                    429 => new BillingProviderException("The billing provider is busy; try again shortly.", BillingFailureKind.Throttled, status, ex),
                    >= 400 and < 500 => new BillingProviderException(detail ?? "The billing provider rejected the request.", BillingFailureKind.Rejected, status, ex),
                    _ => new BillingProviderException("The billing provider is unavailable.", BillingFailureKind.Unavailable, status, ex),
                };
            }

            case ResponseDeserializationException unreadable:
            {
                var status = (int)unreadable.StatusCode;
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status}, target {Target})", operation, status, unreadable.TargetType.Name);
                // A 2xx we cannot read is an unknown outcome; an unreadable error body is still a refusal.
                return status is >= 400 and < 500 and not 401 and not 403 and not 429
                    ? new BillingProviderException("The billing provider rejected the request.", BillingFailureKind.Rejected, status, ex)
                    : new BillingProviderException("The billing provider returned a response that could not be processed. Retrying is safe.", BillingFailureKind.Unavailable, status, ex);
            }

            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogError(ex, "Maxio {Operation} did not complete within its time budget", operation);
                return new BillingProviderException("The billing provider did not answer in time. Retrying is safe.", BillingFailureKind.Timeout, null, ex);

            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {Operation} could not reach the provider", operation);
                return new BillingProviderException("The billing provider is unreachable. Retrying is safe.", BillingFailureKind.Unavailable, null, ex);

            case AuthSchemeException:
                _logger.LogCritical(ex, "Maxio {Operation} has no usable credentials", operation);
                return new BillingProviderException("The billing provider is unavailable.", BillingFailureKind.Misconfigured, null, ex);

            case UnreadableWriteResultException:
                _logger.LogError(ex, "Maxio {Operation} returned a success without the expected record", operation);
                return new BillingProviderException("The billing provider returned an incomplete response. Retrying is safe.", BillingFailureKind.Unavailable, null, ex);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed", operation);
                return new BillingProviderException("The billing provider is unavailable.", BillingFailureKind.Unavailable, null, ex);
        }
    }

    /// <summary>Reads the provider's own error messages through each operation's typed error body.</summary>
    private static string? ProviderMessages(ApiException ex) => ex switch
    {
        ApiException<CreateCustomerError> e => e.Error.Match(
            onCustomerErrorResponseModel: m => m.Errors?.Match(
                onCustomerError: c => c.Customer,
                onListOfString: Join,
                otherwise: _ => null),
            otherwise: _ => null),
        ApiException<CreateSubscriptionError> e => e.Error.Match(
            onErrorListResponseModel: m => Join(m.Errors),
            otherwise: _ => null),
        ApiException<UpdateSubscriptionError> e => e.Error.Match(
            onErrorListResponseModel: m => Join(m.Errors),
            otherwise: _ => null),
        ApiException<CancelSubscriptionError> e => e.Error.Match(
            onCancelSubscriptionErrorResponse: r => r.Match(
                onErrorListResponseModel: m => Join(m.Errors),
                onSingleErrorResponseModel: m => m.Error,
                otherwise: _ => null),
            onNoContent: _ => "Subscription not found.",
            otherwise: _ => null),
        ApiException<ListProductsForProductFamilyError> e => e.Error.Match(
            onString: s => s,
            otherwise: _ => null),
        ApiException<FindSubscriptionError> e => e.Error.Match(
            onNoContent: _ => "Subscription not found.",
            otherwise: _ => null),
        _ => null, // RawError bodies (Case B) are not echoed to callers.
    };

    private static string? Join(IReadOnlyList<string>? messages) =>
        messages is { Count: > 0 } ? string.Join(" ", messages.Where(m => !string.IsNullOrWhiteSpace(m))) : null;

    private void LogWrite(string operation, string target, ConvergeOutcome outcome, int? resultId) =>
        _logger.LogInformation("Maxio {Operation} for {Target}: {Outcome} (id {ResultId})", operation, target, outcome, resultId);

    /// <summary>Short, non-reversible tag for a customer reference so logs never carry the shopper's email.</summary>
    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..12].ToLowerInvariant();

    private sealed record CustomerBox(int Id);

    /// <summary>Maxio answered a write with 2xx but without the record we need to read: an unknown outcome.</summary>
    private sealed class UnreadableWriteResultException : Exception
    {
        public UnreadableWriteResultException(string what) : base($"Maxio returned a success without a readable record ({what}).")
        {
        }
    }
}
