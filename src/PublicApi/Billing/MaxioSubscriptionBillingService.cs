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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted);
    Task<SubscriptionList> ListSubscriptionsAsync(BillingAccount account, CancellationToken requestAborted);
    Task<SubscribeResult> SubscribeAsync(BillingAccount account, string? planHandle, CancellationToken requestAborted);
    Task<CustomerSubscription> SwitchPlanAsync(BillingAccount account, int subscriptionId, string? planHandle, CancellationToken requestAborted);
    Task<CustomerSubscription> CancelAsync(BillingAccount account, int subscriptionId, CancellationToken requestAborted);
}

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing about customers or
/// subscriptions is stored locally: every repeat, race or dropped call is settled against Maxio's own
/// records through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Total time one PublicApi request may spend on Maxio calls (all calls, attempts and backoff).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    internal const int PageSize = 200;  // Maxio's maximum per_page
    internal const int MaxPages = 10;   // page cap: 2,000 rows
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, IMemoryCache cache, ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _cache = cache;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ---------------------------------------------------------------- public operations

    public Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted) =>
        Guard("list plans", requestAborted, isWrite: false, GetCatalogAsync);

    public Task<SubscriptionList> ListSubscriptionsAsync(BillingAccount account, CancellationToken requestAborted) =>
        Guard("list subscriptions", requestAborted, isWrite: false, async ct =>
        {
            var customer = await FindCustomerAsync(account.CustomerReference, ct);
            if (customer?.Id is not int customerId)
            {
                return new SubscriptionList(Array.Empty<CustomerSubscription>(), false);
            }

            var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
            var items = subscriptions.Where(IsInConfiguredFamily).Select(ToCustomerSubscription).ToList();
            return new SubscriptionList(items, truncated);
        });

    public Task<SubscribeResult> SubscribeAsync(BillingAccount account, string? planHandle, CancellationToken requestAborted)
    {
        var handle = RequirePlanHandle(planHandle);
        return Guard("subscribe", requestAborted, isWrite: true, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(handle, ct);
            var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
            var customerId = await EnsureCustomerAsync(account, ct);

            var result = await _converge.Once(
                $"subscribe:{account.CustomerReference}:{plan.Handle}",
                find: t => FindLiveSubscriptionAsync(customerId, plan.Handle, t),
                write: t => CreateSubscriptionAsync(customerId, plan.Handle, collectionMethod, t),
                ct);

            var subscription = ToCustomerSubscription(result.Value);
            _logger.LogInformation(
                "Subscribe {Outcome}: Maxio customer {CustomerId}, subscription {SubscriptionId}, plan {PlanHandle}, state {State}",
                result.Outcome, customerId, subscription.SubscriptionId, plan.Handle, subscription.State);
            return new SubscribeResult(subscription, result.Outcome == ConvergeOutcome.Written);
        });
    }

    public Task<CustomerSubscription> SwitchPlanAsync(BillingAccount account, int subscriptionId, string? planHandle, CancellationToken requestAborted)
    {
        var handle = RequirePlanHandle(planHandle);
        return Guard("switch plan", requestAborted, isWrite: true, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(handle, ct);
            await RequireOwnedSubscriptionAsync(account, subscriptionId, ct);

            var result = await _converge.Once(
                $"subscription:{subscriptionId}",
                find: async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    {
                        return current;
                    }

                    if (!IsLive(current))
                    {
                        throw new BillingException(BillingFailureKind.Conflict,
                            $"Subscription {subscriptionId} is {StateOf(current)} and cannot change plan.");
                    }

                    return null;
                },
                write: t => UpdateProductAsync(subscriptionId, plan.Handle, t),
                ct);

            var subscription = ToCustomerSubscription(result.Value);
            _logger.LogInformation("Switch plan {Outcome}: subscription {SubscriptionId} now on plan {PlanHandle}",
                result.Outcome, subscriptionId, subscription.PlanHandle);
            return subscription;
        });
    }

    public Task<CustomerSubscription> CancelAsync(BillingAccount account, int subscriptionId, CancellationToken requestAborted) =>
        Guard("cancel subscription", requestAborted, isWrite: true, async ct =>
        {
            await RequireOwnedSubscriptionAsync(account, subscriptionId, ct);

            var result = await _converge.Once(
                $"subscription:{subscriptionId}",
                find: async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return IsLive(current) ? null : current; // already canceled/ended: nothing to do
                },
                write: t => CancelImmediatelyAsync(subscriptionId, t),
                ct);

            var subscription = ToCustomerSubscription(result.Value);
            _logger.LogInformation("Cancel {Outcome}: subscription {SubscriptionId} state {State}",
                result.Outcome, subscriptionId, subscription.State);
            return subscription;
        });

    // ---------------------------------------------------------------- catalog

    private async Task<PlanCatalog> GetCatalogAsync(CancellationToken ct)
    {
        var cacheKey = "maxio:plans:" + FamilyHandle;
        if (_cache.TryGetValue(cacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + FamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(p => p.Product))
            {
                if (product is null || string.IsNullOrEmpty(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(product.Id, product.Handle, product.Name ?? product.Handle,
                    product.Description, product.PriceInCents, product.Interval, product.IntervalUnit?.Value));
            }

            if (products.Count < PageSize)
            {
                truncated = false;
                break;
            }
        }

        var catalog = new PlanCatalog(plans, truncated);
        if (truncated)
        {
            _logger.LogWarning("Plan catalog for family {Family} exceeded the {MaxPages}-page cap and was truncated", FamilyHandle, MaxPages);
        }
        else
        {
            _cache.Set(cacheKey, catalog, CatalogCacheDuration);
        }

        return catalog;
    }

    /// <summary>Cross-operation invariant: a plan handle sent to Maxio must be one the configured family offers.</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await GetCatalogAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingException(BillingFailureKind.Incomplete,
                "The plan catalog is too large to verify the requested plan right now.");
        }

        throw new BillingException(BillingFailureKind.InvalidRequest, $"'{handle}' is not an available subscription plan.");
    }

    private static string RequirePlanHandle(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "planHandle is required.");
        }

        return planHandle.Trim();
    }

    // ---------------------------------------------------------------- customer (REPEATS R1)

    private async Task<int> EnsureCustomerAsync(BillingAccount account, CancellationToken ct)
    {
        var result = await _converge.Once(
            $"customer:{account.CustomerReference}",
            find: t => FindCustomerAsync(account.CustomerReference, t),
            write: t => CreateCustomerAsync(account, t),
            ct);

        if (result.Value.Id is not int customerId)
        {
            throw new BillingException(BillingFailureKind.ProviderUnavailable, "The billing provider returned a customer without an id.");
        }

        if (result.Outcome != ConvergeOutcome.Found)
        {
            _logger.LogInformation("Maxio customer {CustomerId} {Outcome} for reference {Reference}", customerId, result.Outcome, account.CustomerReference);
        }

        return customerId;
    }

    private async Task<M.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            if (customer is null || !string.Equals(customer.Reference, reference, StringComparison.Ordinal))
            {
                _logger.LogWarning("Maxio customer lookup by reference {Reference} returned a non-matching record", reference);
                return null;
            }

            return customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference
        }
    }

    private async Task<M.Customer> CreateCustomerAsync(BillingAccount account, CancellationToken ct)
    {
        var (firstName, lastName) = NamesFor(account);
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new M.CreateCustomerRequest
                {
                    Customer = new M.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = account.Email,
                        Reference = account.CustomerReference,
                    },
                },
            },
            cancellationToken: ct);
        return response.Customer;
    }

    /// <summary>
    /// eShopOnWeb users have no name fields; Maxio requires first and last name. The first name is the
    /// e-mail local part and the last name a fixed marker, so the customer is recognisable in Maxio.
    /// </summary>
    private static (string FirstName, string LastName) NamesFor(BillingAccount account)
    {
        var source = account.Email.Contains('@') ? account.Email : account.UserName;
        var local = source.Split('@')[0].Trim();
        return (string.IsNullOrEmpty(local) ? "eShop" : local, "eShopOnWeb Shopper");
    }

    // ---------------------------------------------------------------- subscriptions (REPEATS R2–R4)

    private async Task<(IReadOnlyList<M.Subscription> Items, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = new List<M.Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var responses = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize },
                cancellationToken: ct);

            // The customer_id filter is the provider's; the match on the key is ours.
            items.AddRange(responses
                .Select(r => r.Subscription)
                .OfType<M.Subscription>()
                .Where(s => s.Customer?.Id == customerId));

            if (responses.Count < PageSize)
            {
                return (items, false);
            }
        }

        _logger.LogWarning("Subscriptions of Maxio customer {CustomerId} exceeded the {MaxPages}-page cap and were truncated", customerId, MaxPages);
        return (items, true);
    }

    private async Task<M.Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
        var match = subscriptions
            .Where(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal))
            .OrderBy(s => s.Id)
            .FirstOrDefault();

        if (match is null && truncated)
        {
            // Fail closed: "not found" in a cut-short list could create a duplicate subscription.
            throw new BillingException(BillingFailureKind.Incomplete,
                "Too many subscriptions to verify safely; the subscription was not created.");
        }

        return match;
    }

    private async Task<M.Subscription> CreateSubscriptionAsync(int customerId, string planHandle, CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        // No card is captured in this flow: bill by invoice instead of charging a payment
                        // method at signup (automatic collection is refused with "No payment method was on file").
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: ct);

        return response.Subscription
               ?? await FindLiveSubscriptionAsync(customerId, planHandle, ct)
               ?? throw new BillingException(BillingFailureKind.ProviderUnavailable,
                   "The billing provider accepted the subscription but returned no record; retrying is safe.");
    }

    /// <summary>
    /// The invoice-based collection method valid for the site's architecture: <c>remittance</c> on
    /// Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites (rules createSubscription.1/.6/.40).
    /// The site's architecture is read once from Maxio and cached; it is a property of the site, not of the request.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        const string cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _logger.LogInformation("Maxio site relationship invoicing {Enabled}; subscriptions use payment collection method {Method}",
            site.RelationshipInvoicingEnabled, method.Value);
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    /// <summary>Ownership invariant: the subscription id must be one of the caller's own subscriptions.</summary>
    private async Task RequireOwnedSubscriptionAsync(BillingAccount account, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(BillingFailureKind.NotFound, $"Subscription {subscriptionId} was not found.");

        var customer = await FindCustomerAsync(account.CustomerReference, ct);
        if (customer?.Id is not int customerId)
        {
            throw notFound;
        }

        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
        if (subscriptions.Any(s => s.Id == subscriptionId && IsInConfiguredFamily(s)))
        {
            return;
        }

        if (truncated)
        {
            throw new BillingException(BillingFailureKind.Incomplete, "Too many subscriptions to verify ownership right now.");
        }

        throw notFound;
    }

    private async Task<M.Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return response.Subscription
               ?? throw new BillingException(BillingFailureKind.ProviderUnavailable, "The billing provider returned no subscription record.");
    }

    /// <summary>Immediate product change (no proration; the new price applies from the next billing period).</summary>
    private async Task<M.Subscription> UpdateProductAsync(int subscriptionId, string planHandle, CancellationToken ct)
    {
        var response = await _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new M.UpdateSubscriptionRequest
                {
                    Subscription = new M.UpdateSubscription { ProductHandle = planHandle },
                },
            },
            cancellationToken: ct);

        var updated = response.Subscription;
        if (updated is null || !string.Equals(updated.Product?.Handle, planHandle, StringComparison.Ordinal))
        {
            updated = await ReadSubscriptionAsync(subscriptionId, ct);
        }

        if (!string.Equals(updated.Product?.Handle, planHandle, StringComparison.Ordinal))
        {
            throw new BillingException(BillingFailureKind.ProviderUnavailable,
                "The billing provider accepted the plan change but the subscription is not on the new plan.");
        }

        return updated;
    }

    /// <summary>Immediate cancellation: no schedule options are sent.</summary>
    private async Task<M.Subscription> CancelImmediatelyAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return response.Subscription ?? await ReadSubscriptionAsync(subscriptionId, ct);
    }

    // ---------------------------------------------------------------- mapping helpers

    private static readonly SubscriptionState[] EndedStates =
    {
        SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.TrialEnded,
    };

    /// <summary>Live = not in an end-of-life state. An unknown or missing state counts as live (fails safe against duplicates).</summary>
    internal static bool IsLive(M.Subscription s) => s.State is null || !EndedStates.Any(e => e == s.State);

    private static string StateOf(M.Subscription s) => s.State?.Value ?? "unknown";

    private bool IsInConfiguredFamily(M.Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, FamilyHandle, StringComparison.Ordinal);

    private static CustomerSubscription ToCustomerSubscription(M.Subscription s)
    {
        var state = s.State;
        return new CustomerSubscription(
            SubscriptionId: s.Id ?? 0,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            State: StateOf(s),
            IsActive: state is not null && (state == SubscriptionState.Active || state == SubscriptionState.Trialing),
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            NextBillingAt: s.NextAssessmentAt,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CanceledAt: s.CanceledAt,
            PendingPlanHandle: s.NextProductHandle);
    }

    // ---------------------------------------------------------------- budget + error boundary

    /// <summary>
    /// Runs one operation under the whole-call budget and translates every SDK failure into a
    /// <see cref="BillingException"/>. Reads are also cut when the caller disconnects; writes run on the
    /// budget alone, so a hang-up never aborts a write Maxio may already be carrying out.
    /// </summary>
    private async Task<T> Guard<T>(string operation, CancellationToken requestAborted, bool isWrite, Func<CancellationToken, Task<T>> body)
    {
        using var budget = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(CallBudget);

        try
        {
            return await body(budget.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && !isWrite)
        {
            throw; // the caller went away; not a provider failure
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} did not complete within {Budget}", operation, CallBudget);
            throw new BillingException(BillingFailureKind.ProviderUnavailable,
                "The billing provider did not respond in time. Retrying the request is safe.", ex);
        }
        catch (Exception ex) when (Translate(operation, ex) is { } translated)
        {
            throw translated;
        }
    }

    private BillingException? Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateCustomerError> e:
                return e.Error.Match(
                    onCustomerErrorResponseModel: body => Rejected(operation, e, ErrorsOf(body)),
                    otherwise: raw => FromStatus(operation, e, raw.ReadAsString()));
            case ApiException<CreateSubscriptionError> e:
                return e.Error.Match(
                    onErrorListResponseModel: body => Rejected(operation, e, body.Errors),
                    otherwise: raw => FromStatus(operation, e, raw.ReadAsString()));
            case ApiException<UpdateSubscriptionError> e:
                return e.Error.Match(
                    onErrorListResponseModel: body => Rejected(operation, e, body.Errors),
                    otherwise: raw => FromStatus(operation, e, raw.ReadAsString()));
            case ApiException<CancelSubscriptionError> e:
                return e.Error.Match(
                    onCancelSubscriptionErrorResponse: body => Rejected(operation, e, ErrorsOf(body)),
                    onNoContent: raw => FromStatus(operation, e, raw.ReadAsString()),
                    otherwise: raw => FromStatus(operation, e, raw.ReadAsString()));
            case ApiException<ListProductsForProductFamilyError> e:
                return e.Error.Match(
                    onString: text => ConfigurationProblem(operation, e,
                        "The configured product family (Maxio:ProductFamilyHandle) was not found at the billing provider."),
                    otherwise: raw => FromStatus(operation, e, raw.ReadAsString()));
            case ApiException<RawError> e:
                return FromStatus(operation, e, e.Error.ReadAsString());
            case ResponseDeserializationException e:
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status}, expected {Type})",
                    operation, (int)e.StatusCode, e.TargetType?.Name);
                return new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed.", ex, e.StatusCode);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
                return new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider did not respond in time. Retrying the request is safe.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio {Operation} could not reach the provider", operation);
                return new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider is unreachable. Retrying the request is safe.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Operation}: credentials are not configured", operation);
                return new BillingException(BillingFailureKind.ProviderUnavailable, "Billing is not available right now.", ex);
            default:
                return null;
        }
    }

    private BillingException Rejected(string operation, ApiException ex, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} rejected with HTTP {Status}: {Errors}", operation, (int)ex.StatusCode, string.Join(" | ", errors));
        var message = errors.Count == 0
            ? "The billing provider rejected the request."
            : "The billing provider rejected the request: " + string.Join("; ", errors);
        return new BillingException(BillingFailureKind.Rejected, message, ex, ex.StatusCode, errors);
    }

    private BillingException ConfigurationProblem(string operation, ApiException ex, string message)
    {
        _logger.LogError("Maxio {Operation} failed with HTTP {Status}: {Message}", operation, (int)ex.StatusCode, message);
        return new BillingException(BillingFailureKind.ProviderUnavailable, "Subscription plans are not available right now.", ex, ex.StatusCode);
    }

    private BillingException FromStatus(string operation, ApiException ex, string? body)
    {
        var status = ex.StatusCode;
        switch ((int)status)
        {
            case 401:
            case 403:
                _logger.LogError("Maxio {Operation}: HTTP {Status} — the configured Maxio credentials or site are wrong", operation, (int)status);
                return new BillingException(BillingFailureKind.ProviderUnavailable, "Billing is not available right now.", ex, status);
            case 429:
                _logger.LogWarning("Maxio {Operation} rate limited (HTTP 429): {Body}", operation, Truncate(body));
                return new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider is busy. Please retry shortly.", ex, status);
            case 404:
                _logger.LogWarning("Maxio {Operation}: HTTP 404", operation);
                return new BillingException(BillingFailureKind.NotFound, "The requested billing record was not found.", ex, status);
            case 400:
            case 422:
                return Rejected(operation, ex, ErrorsFromRawBody(body));
            default:
                _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}: {Body}", operation, (int)status, Truncate(body));
                return new BillingException(BillingFailureKind.ProviderUnavailable,
                    "The billing provider failed to process the request.", ex, status);
        }
    }

    private static IReadOnlyList<string> ErrorsOf(M.CustomerErrorResponseModel body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        if (body.Errors.TryGetListOfString(out var list))
        {
            return list;
        }

        if (body.Errors.TryGetCustomerError(out var customerError))
        {
            return string.IsNullOrEmpty(customerError.Customer) ? Array.Empty<string>() : new[] { customerError.Customer };
        }

        return body.Errors.TryGetUnknown(out var raw) ? new[] { raw.ToString() } : Array.Empty<string>();
    }

    private static IReadOnlyList<string> ErrorsOf(M.AnyOf.CancelSubscriptionErrorResponse body)
    {
        if (body.TryGetErrorListResponseModel(out var list))
        {
            return list.Errors;
        }

        if (body.TryGetSingleErrorResponseModel(out var single))
        {
            return new[] { single.Error };
        }

        return body.TryGetUnknown(out var raw) ? new[] { raw.ToString() } : Array.Empty<string>();
    }

    /// <summary>Best-effort read of Maxio's <c>{"errors": [...]}</c> / <c>{"error": "..."}</c> shapes from an untyped body.</summary>
    private static IReadOnlyList<string> ErrorsFromRawBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString()).ToList();
                }

                if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    return new[] { error.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
            // not JSON (e.g. a gateway page) — no caller-safe detail to extract
        }

        return Array.Empty<string>();
    }

    private static string? Truncate(string? body) => body is { Length: > 500 } ? body[..500] + "…" : body;
}
