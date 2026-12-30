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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBillingService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeOutcome> SubscribeAsync(BillingCustomerIdentity customer, string planHandle, CancellationToken cancellationToken);
    Task<SubscriptionList> GetSubscriptionsAsync(BillingCustomerIdentity customer, CancellationToken cancellationToken);
    Task<BillingSubscription> SwitchPlanAsync(BillingCustomerIdentity customer, int subscriptionId, string planHandle, CancellationToken cancellationToken);
    Task<BillingSubscription> CancelAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken cancellationToken);
}

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing is stored locally: every repeat,
/// race or dropped call is settled against Maxio's own records (customer by reference, subscription by reference or
/// by state), so a double-click or a retried request yields one customer / one subscription and a success for every
/// caller.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PlanPageSize = 200;          // ListProductsForProductFamilyRequest.PerPage maximum
    private const int PlanPageCap = 10;            // never walk more than 2,000 products
    private const int SubscriptionListCapHint = 200; // a list this long may have been capped by the provider

    // States in which a subscription still holds its plan (Models/Enums/SubscriptionState.cs).
    private static readonly SubscriptionState[] LiveStates =
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Assessing, SubscriptionState.Pending,
        SubscriptionState.SoftFailure, SubscriptionState.PastDue, SubscriptionState.AwaitingSignup,
        SubscriptionState.Paused, SubscriptionState.OnHold,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly MaxioSettings _settings;
    private readonly TimeSpan _budget;
    private CollectionMethod? _invoiceCollectionMethod; // read once from the site; immutable per site

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        KeyedTurns turns,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _turns = turns;
        _cache = cache;
        _logger = logger;
        _settings = settings.Value;
        _budget = TimeSpan.FromSeconds(_settings.CallBudgetSeconds);
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ------------------------------------------------------------------ plans

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        Boundary("list plans", () => GetCatalogAsync(refresh: false, cancellationToken), cancellationToken);

    private async Task<PlanCatalog> GetCatalogAsync(bool refresh, CancellationToken ct)
    {
        var cacheKey = "maxio:plans:" + FamilyHandle;
        if (!refresh && _settings.PlanCacheSeconds > 0 && _cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
            return cached;

        var plans = new List<SubscriptionPlan>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var products = await Read(c => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + FamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: c), ct);

            foreach (var product in products.Select(p => p.Product))
            {
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                    continue;
                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard ?? false));
            }

            if (products.Count < PlanPageSize)
                break;
            if (page >= PlanPageCap)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan catalog for family {FamilyHandle} exceeds {Cap} pages; result truncated.", FamilyHandle, PlanPageCap);
                break;
            }
        }

        var catalog = new PlanCatalog(plans, truncated);
        if (_settings.PlanCacheSeconds > 0)
            _cache.Set(cacheKey, catalog, TimeSpan.FromSeconds(_settings.PlanCacheSeconds));
        return catalog;
    }

    /// <summary>The plan handle a caller asks for must be one this application offers (a product of the configured family).</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw BillingException.BadRequest("planHandle is required.");
        var handle = planHandle.Trim();

        var plan = (await GetCatalogAsync(refresh: false, ct)).Plans.FirstOrDefault(p => p.Handle == handle)
                   ?? (await GetCatalogAsync(refresh: true, ct)).Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is null)
            throw BillingException.BadRequest($"'{handle}' is not an available subscription plan.");
        if (plan.RequiresPaymentMethod)
            throw BillingException.Rejected($"Plan '{handle}' requires a payment method, which this API does not collect.");
        return plan;
    }

    // ------------------------------------------------------------------ subscribe

    public Task<SubscribeOutcome> SubscribeAsync(BillingCustomerIdentity customer, string planHandle, CancellationToken cancellationToken) =>
        Boundary("subscribe", async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, cancellationToken);
            var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
            var customerId = maxioCustomer.Id ?? throw BillingException.ProviderError("The billing provider returned a customer without an id.");

            // One intent = (customer, plan). Same-key callers take turns; the provider's records settle the rest.
            using var turn = await _turns.AcquireAsync($"subscribe:{customer.Reference}:{plan.Handle}", cancellationToken);

            var existing = await ListSubscriptionsAsync(customerId, cancellationToken);
            var live = FindLiveOnPlan(existing, plan.Handle);
            if (live is not null)
            {
                _logger.LogInformation("Subscribe repeat: customer {CustomerReference} already holds subscription {SubscriptionId} on {PlanHandle}.",
                    customer.Reference, live.Id, plan.Handle);
                return new SubscribeOutcome(ToModel(live), Created: false);
            }

            // Deterministic reference: concurrent duplicates (other instances) compute the same value, and it is never
            // reused after a cancel because earlier subscriptions on the plan are counted.
            var prefix = $"{customer.Reference}:{plan.Handle}:";
            var sequence = existing.Count(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.Ordinal));
            var reference = prefix + (sequence + 1);
            var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);

            try
            {
                var response = await Write(c => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                Reference = reference,
                                // No card is collected by this API: the shopper is billed by invoice.
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    }, cancellationToken: c));

                var created = response.Subscription
                              ?? await FindSubscriptionByReferenceAsync(reference, customer.Reference, cancellationToken)
                              ?? throw BillingException.ProviderError("The billing provider accepted the subscription but returned no record of it.");
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({Reference}) for {CustomerReference} on {PlanHandle}.",
                    created.Id, reference, customer.Reference, plan.Handle);
                return new SubscribeOutcome(ToModel(created), Created: true);
            }
            catch (Exception ex) when (IsUnknownOrRefused(ex))
            {
                // A refusal, a timeout or a dropped connection: the subscription may exist anyway. Settle it by key.
                var landed = await FindSubscriptionByReferenceAsync(reference, customer.Reference, CancellationToken.None)
                             ?? FindLiveOnPlan(await ListSubscriptionsAsync(customerId, CancellationToken.None), plan.Handle);
                if (landed is not null)
                {
                    _logger.LogWarning(ex, "Create subscription {Reference} failed in transit but the subscription exists ({SubscriptionId}); returning it.",
                        reference, landed.Id);
                    return new SubscribeOutcome(ToModel(landed), Created: true);
                }
                throw;
            }
        }, cancellationToken);

    /// <summary>Find-or-create the Maxio customer for the shopper, keyed by the customer reference (unique at Maxio).</summary>
    private async Task<Customer> EnsureCustomerAsync(BillingCustomerIdentity identity, CancellationToken ct)
    {
        using var turn = await _turns.AcquireAsync("customer:" + identity.Reference, ct);

        var found = await FindCustomerAsync(identity.Reference, ct);
        if (found is not null)
            return found;

        try
        {
            var response = await Write(c => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = identity.FirstName,
                            LastName = identity.LastName,
                            Email = identity.Email,
                            Reference = identity.Reference,
                        },
                    },
                }, cancellationToken: c));
            _logger.LogInformation("Created Maxio customer {CustomerId} for {CustomerReference}.", response.Customer.Id, identity.Reference);
            return response.Customer;
        }
        catch (Exception ex) when (IsUnknownOrRefused(ex))
        {
            // "Reference already taken", a timeout or a dropped connection: the customer may exist. Settle it by key.
            var landed = await FindCustomerAsync(identity.Reference, CancellationToken.None);
            if (landed is not null)
            {
                _logger.LogWarning(ex, "Create customer {CustomerReference} failed but the customer exists ({CustomerId}); using it.",
                    identity.Reference, landed.Id);
                return landed;
            }
            throw;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Read(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            // Match on the key we sent, never trust a lookup blindly.
            return string.Equals(response.Customer.Reference, reference, StringComparison.Ordinal) ? response.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, string customerReference, CancellationToken ct)
    {
        try
        {
            var response = await Read(c => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: c), ct);
            var subscription = response.Subscription;
            if (subscription is null || !string.Equals(subscription.Reference, reference, StringComparison.Ordinal))
                return null;
            if (subscription.Customer?.Reference is { } owner && !string.Equals(owner, customerReference, StringComparison.Ordinal))
                return null;
            return subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _) || ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// The invoice-style collection method the site's architecture accepts: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement sites (Models/CreateSubscription.cs, PaymentCollectionMethod).
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_invoiceCollectionMethod is { } known)
            return known;

        var response = await Read(c => _client.Sites.ReadSite(cancellationToken: c), ct);
        var method = response.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _invoiceCollectionMethod = method;
        _logger.LogInformation("Maxio site uses {Architecture}; subscriptions are created with payment collection method {CollectionMethod}.",
            response.Site.RelationshipInvoicingEnabled == true ? "Relationship Invoicing" : "statements", method.Value);
        return method;
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await Read(c => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
        return response.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => s.Product?.Handle == planHandle && IsLive(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    // ------------------------------------------------------------------ my subscriptions

    public Task<SubscriptionList> GetSubscriptionsAsync(BillingCustomerIdentity customer, CancellationToken cancellationToken) =>
        Boundary("list subscriptions", async () =>
        {
            // A shopper who never subscribed has no Maxio customer: answer with an empty list, create nothing.
            var maxioCustomer = await FindCustomerAsync(customer.Reference, cancellationToken);
            if (maxioCustomer?.Id is not int customerId)
                return new SubscriptionList(Array.Empty<BillingSubscription>(), MayBeIncomplete: false);

            var subscriptions = await ListSubscriptionsAsync(customerId, cancellationToken);
            var models = subscriptions
                .OrderByDescending(s => IsLive(s.State))
                .ThenByDescending(s => s.CreatedAt)
                .Select(ToModel)
                .ToList();
            return new SubscriptionList(models, MayBeIncomplete: subscriptions.Count >= SubscriptionListCapHint);
        }, cancellationToken);

    // ------------------------------------------------------------------ switch plan

    public Task<BillingSubscription> SwitchPlanAsync(BillingCustomerIdentity customer, int subscriptionId, string planHandle, CancellationToken cancellationToken) =>
        Boundary("switch plan", async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, cancellationToken);
            await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            using var turn = await _turns.AcquireAsync("subscription:" + subscriptionId, cancellationToken);

            var current = await ReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (current.Product?.Handle == plan.Handle)
                return ToModel(current); // already on the requested plan: the intent is satisfied
            if (!IsLive(current.State))
                throw BillingException.Conflict($"Subscription {subscriptionId} is {StateText(current.State)}; only an active subscription can switch plans.");

            try
            {
                // Immediate product change (product_change_delayed left unset); the new price applies from the next period.
                var response = await Write(c => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: c));

                var updated = response.Subscription?.Product?.Handle == plan.Handle
                    ? response.Subscription
                    : await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (updated.Product?.Handle != plan.Handle)
                    throw BillingException.ProviderError("The billing provider accepted the plan change but the subscription is not on the new plan.");

                _logger.LogInformation("Switched Maxio subscription {SubscriptionId} for {CustomerReference} to {PlanHandle}.",
                    subscriptionId, customer.Reference, plan.Handle);
                return ToModel(updated);
            }
            catch (Exception ex) when (IsUnknownOrRefused(ex))
            {
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after.Product?.Handle == plan.Handle)
                {
                    _logger.LogWarning(ex, "Switch of subscription {SubscriptionId} failed in transit but it is on {PlanHandle}; returning it.",
                        subscriptionId, plan.Handle);
                    return ToModel(after);
                }
                throw;
            }
        }, cancellationToken);

    // ------------------------------------------------------------------ cancel

    public Task<BillingSubscription> CancelAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken cancellationToken) =>
        Boundary("cancel subscription", async () =>
        {
            await RequireOwnedSubscriptionAsync(customer, subscriptionId, cancellationToken);

            using var turn = await _turns.AcquireAsync("subscription:" + subscriptionId, cancellationToken);

            var current = await ReadSubscriptionAsync(subscriptionId, cancellationToken);
            if (current.State == SubscriptionState.Canceled)
                return ToModel(current); // already canceled: the intent is satisfied

            try
            {
                // No schedule options: Maxio cancels immediately.
                var response = await Write(c => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c));

                var canceled = response.Subscription?.State == SubscriptionState.Canceled
                    ? response.Subscription
                    : await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} for {CustomerReference}.", subscriptionId, customer.Reference);
                return ToModel(canceled);
            }
            catch (Exception ex) when (IsUnknownOrRefused(ex))
            {
                // Includes 422 "already canceled" — what a resent DELETE answers after a lost response.
                var after = await ReadSubscriptionAsync(subscriptionId, CancellationToken.None);
                if (after.State == SubscriptionState.Canceled)
                    return ToModel(after);
                throw;
            }
        }, cancellationToken);

    /// <summary>The subscription id must be one of the caller's own (listed for the caller's Maxio customer).</summary>
    private async Task RequireOwnedSubscriptionAsync(BillingCustomerIdentity customer, int subscriptionId, CancellationToken ct)
    {
        var maxioCustomer = await FindCustomerAsync(customer.Reference, ct);
        if (maxioCustomer?.Id is int customerId)
        {
            var subscriptions = await ListSubscriptionsAsync(customerId, ct);
            if (subscriptions.Any(s => s.Id == subscriptionId))
                return;
        }
        throw BillingException.NotFound($"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await Read(c => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), ct);
        return response.Subscription ?? throw BillingException.ProviderError("The billing provider returned no subscription.");
    }

    // ------------------------------------------------------------------ mapping

    private static bool IsLive(SubscriptionState? state) => state is not null && LiveStates.Contains(state);

    private static string StateText(SubscriptionState? state) => state?.Value ?? "unknown";

    private static BillingSubscription ToModel(Subscription s) => new(
        s.Id ?? 0,
        StateText(s.State),
        IsLive(s.State),
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        IsLive(s.State) ? s.CurrentPeriodEndsAt ?? s.NextAssessmentAt : null,
        s.CurrentPeriodStartedAt,
        s.CanceledAt,
        s.CreatedAt,
        s.PaymentCollectionMethod?.Value);

    // ------------------------------------------------------------------ call budget & failure translation

    private sealed class BudgetExceededException : Exception
    {
        public BudgetExceededException(Exception inner) : base("Maxio call budget exhausted.", inner) { }
    }

    /// <summary>A read: bounded by the call budget and by the caller hanging up.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(_budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new BudgetExceededException(ex);
        }
    }

    /// <summary>A write: bounded by the call budget only — a caller hanging up must not cut a write Maxio may be carrying out.</summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(_budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException ex)
        {
            throw new BudgetExceededException(ex);
        }
    }

    /// <summary>Failures after which a write may nevertheless have happened (or the record already exists).</summary>
    private static bool IsUnknownOrRefused(Exception ex) =>
        ex is BudgetExceededException
        || (ex is SdkException && ex is not AuthSchemeException);

    /// <summary>The one place SDK failures become <see cref="BillingException"/> — same ladder for every operation.</summary>
    private async Task<T> Boundary<T>(string operation, Func<Task<T>> body, CancellationToken callerToken)
    {
        try
        {
            return await body();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw; // the caller went away; not a provider failure
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ => Log(BillingException.ProviderError("The subscription plan catalog is not available.", ex), operation,
                    "Maxio product family not found — check Maxio:ProductFamilyHandle", ex),
                otherwise: _ => FromStatus(operation, ex, null));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match<string?>(
                onCustomerErrorResponseModel: m => m.Errors?.Match<string?>(
                    onCustomerError: e => e.Customer,
                    onListOfString: list => string.Join("; ", list),
                    otherwise: _ => null),
                otherwise: _ => null));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match<string?>(
                onErrorListResponseModel: m => string.Join("; ", m.Errors),
                otherwise: _ => null));
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match<string?>(
                onErrorListResponseModel: m => string.Join("; ", m.Errors),
                otherwise: _ => null));
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match<string?>(
                onCancelSubscriptionErrorResponse: body => body.Match<string?>(
                    onErrorListResponseModel: m => string.Join("; ", m.Errors),
                    onSingleErrorResponseModel: m => m.Error,
                    otherwise: _ => null),
                onNoContent: _ => null,
                otherwise: _ => null));
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, null);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(operation, ex, null);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown; otherwise the provider refused and only the detail was lost.
            throw (int)ex.StatusCode is >= 200 and < 300
                ? Log(BillingException.ProviderError("The billing provider returned a response that could not be processed.", ex), operation, "unreadable Maxio response", ex)
                : FromStatus(operation, ex, null);
        }
        catch (BudgetExceededException ex)
        {
            throw Log(BillingException.Timeout("The billing provider did not respond in time. Please retry; repeating the request is safe.", ex),
                operation, "Maxio call budget exhausted", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw Log(BillingException.Timeout("The billing provider did not respond in time. Please retry; repeating the request is safe.", ex),
                operation, "Maxio attempt timed out", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw Log(BillingException.Unavailable("The billing provider is unreachable. Please retry; repeating the request is safe.", ex),
                operation, "Maxio unreachable", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Log(BillingException.ProviderError("Billing is not available.", ex), operation, "Maxio credentials missing", ex);
        }
    }

    private BillingException FromStatus(string operation, ApiException ex, string? providerMessage)
    {
        var status = (int)ex.StatusCode;
        var detail = string.IsNullOrWhiteSpace(providerMessage) ? null : providerMessage.Trim();

        BillingException result = status switch
        {
            // Our credentials or our quota: the caller did nothing wrong.
            401 or 403 => BillingException.ProviderError("Billing is not available.", ex),
            429 => BillingException.Unavailable("Billing is temporarily busy. Please retry shortly.", ex),
            404 => BillingException.NotFound(detail ?? "The billing record was not found.", ex),
            // The provider refused the caller's request: hand back its reason.
            >= 400 and < 500 => BillingException.Rejected(detail ?? "The billing provider refused the request.", ex),
            _ => BillingException.ProviderError("The billing provider failed to process the request.", ex),
        };

        if (status is 401 or 403 or >= 500)
            _logger.LogError(ex, "Maxio {Operation} failed with HTTP {Status}.", operation, status);
        else
            _logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {ProviderMessage}", operation, status, detail ?? "(no detail)");
        return result;
    }

    private BillingException Log(BillingException result, string operation, string what, Exception ex)
    {
        _logger.LogError(ex, "Maxio {Operation}: {What}.", operation, what);
        return result;
    }
}
