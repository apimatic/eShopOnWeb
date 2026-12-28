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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class MaxioSubscriptionBilling : ISubscriptionBilling
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionBilling> _logger;

    public MaxioSubscriptionBilling(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        ILogger<MaxioSubscriptionBilling> logger)
    {
        _client = client;
        _settings = settings;
        _converge = converge;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard("list plans", () => Bounded(ct, token => LoadPlansAsync(token)));

    public Task<UserSubscription> SubscribeAsync(string userKey, string planHandle, CancellationToken ct) =>
        Guard("subscribe", () => Bounded(CancellationToken.None, async token =>
        {
            var handle = RequireHandle(planHandle);
            await RequireOfferedPlanAsync(handle, token);

            var customer = await EnsureCustomerAsync(userKey, token);
            var customerId = customer.Id ?? throw new InvalidOperationException("Maxio returned a customer without an id.");
            var baseReference = SubscriptionReference(userKey, handle);

            // The subscription reference is the idempotency key: one live subscription per user and plan.
            var sub = await _converge.Once<MaxioSubscription>($"sub:{baseReference}",
                find: async t => (await ListCustomerSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsForKey(s, baseReference) && IsLive(s)),
                write: async t =>
                {
                    // Maxio keeps references unique even after a cancel, so a re-subscribe to the same plan
                    // takes the next free suffix (:1, :2, ...) while a live record is always found first.
                    var taken = (await ListCustomerSubscriptionsAsync(customerId, t)).Count(s => IsForKey(s, baseReference));
                    var reference = taken == 0 ? baseReference : $"{baseReference}:{taken}";                    var response = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerReference = customer.Reference,
                                    PaymentCollectionMethod = CollectionMethodOrDefault(),
                                    Reference = reference,
                                }
                            }
                        }, cancellationToken: t);
                    return response.Subscription ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Subscribed to plan {Plan}: subscription {SubscriptionId}", handle, sub.Id);
            return ToDto(sub);
        }));

    public Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(string userKey, CancellationToken ct) =>
        Guard("list subscriptions", () => Bounded(ct, async token =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userKey), token);
            if (customer?.Id is not int customerId) return (IReadOnlyList<UserSubscription>)Array.Empty<UserSubscription>();

            var subs = await ListCustomerSubscriptionsAsync(customerId, token);
            return (IReadOnlyList<UserSubscription>)subs.Select(ToDto).ToList();
        }));

    public Task<UserSubscription> SwitchPlanAsync(string userKey, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard("switch plan", () => Bounded(CancellationToken.None, async token =>
        {
            var handle = RequireHandle(planHandle);
            await RequireOfferedPlanAsync(handle, token);
            var current = await ReadOwnedAsync(userKey, subscriptionId, token);

            if (current.State == SubscriptionState.Canceled || current.State == SubscriptionState.Expired)
                throw new BillingException(BillingFailure.Conflict, "A canceled subscription cannot change plan.");

            var moved = await _converge.Once<MaxioSubscription>($"mig:{subscriptionId}:{handle}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s?.Product?.Handle == handle ? s : null;
                },
                write: async t =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle }
                            }
                        }, cancellationToken: t);
                    return response.Subscription ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} moved to plan {Plan}", subscriptionId, handle);
            return ToDto(moved);
        }));

    public Task<UserSubscription> CancelAsync(string userKey, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", () => Bounded(CancellationToken.None, async token =>
        {
            await ReadOwnedAsync(userKey, subscriptionId, token);

            var canceled = await _converge.Once<MaxioSubscription>($"cancel:{subscriptionId}",
                find: async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
                    return response.Subscription ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(canceled);
        }));

    // ---- plans ---------------------------------------------------------------------------------

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BillingException(BillingFailure.Unavailable, "The configured product family does not exist.", ex);
            }

            foreach (var p in items.Select(i => i.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlan(p.Handle, p.Name ?? p.Handle, p.Description,
                    p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.ToString()));
            }

            if (items.Count < PageSize) return new PlanCatalog(plans, false);
        }
        return new PlanCatalog(plans, true);
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await LoadPlansAsync(ct);
        if (catalog.Plans.Any(p => p.Handle == handle)) return;
        if (catalog.Truncated)
            throw new BillingException(BillingFailure.Unavailable, "The plan catalog could not be fully read; try again later.");
        throw new BillingException(BillingFailure.InvalidRequest, $"'{handle}' is not an available subscription plan.");
    }

    // ---- customers -----------------------------------------------------------------------------

    private async Task<Customer> EnsureCustomerAsync(string userKey, CancellationToken ct)
    {
        var reference = CustomerReference(userKey);
        return await _converge.Once<Customer>($"cust:{reference}",
            find: t => FindCustomerAsync(reference, t),
            write: async t =>
            {
                var local = reference.Split('@')[0];
                var response = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                                LastName = "Shopper",
                                Email = reference,
                                Reference = reference,
                            }
                        }
                    }, cancellationToken: t);
                return response.Customer ?? throw new InvalidOperationException("Maxio returned no customer.");
            }, ct);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            // A match carries the key we sent.
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---- subscriptions -------------------------------------------------------------------------

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return response.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<MaxioSubscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; otherwise it is "not found".</summary>
    private async Task<MaxioSubscription> ReadOwnedAsync(string userKey, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub?.Customer?.Reference is not { } owner || owner != CustomerReference(userKey))
            throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
        return sub;
    }

    // ---- helpers -------------------------------------------------------------------------------

    private CollectionMethod? CollectionMethodOrDefault() =>
        CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m) ? m : null;

    private static bool IsForKey(MaxioSubscription s, string baseReference) =>
        s.Reference is { } r && (r == baseReference || r.StartsWith(baseReference + ":", StringComparison.Ordinal));

    private static bool IsLive(MaxioSubscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired;

    private static string CustomerReference(string userKey) => userKey.Trim().ToLowerInvariant();

    private static string SubscriptionReference(string userKey, string planHandle) =>
        $"eshop:{CustomerReference(userKey)}:{planHandle}";

    private static string RequireHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(BillingFailure.InvalidRequest, "A plan handle is required.");
        return handle.Trim();
    }

    private static UserSubscription ToDto(MaxioSubscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.State?.ToString(),
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    /// <summary>
    /// One home for the total budget. A read also stops when the caller hangs up; a write runs on the
    /// budget alone so a hang-up never cuts it after Maxio may have acted (a retry then finds the record).
    /// </summary>
    private async Task<T> Bounded<T>(CancellationToken callerToken, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.");
        }
    }

    /// <summary>The single ladder turning SDK failures into caller-safe BillingExceptions.</summary>
    private async Task<T> Guard<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} unreachable", operation);
            throw new BillingException(BillingFailure.Unavailable, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or unusable", operation);
            throw new BillingException(BillingFailure.Unavailable, "The billing system is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = ErrorText(ex);
            _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}: {Detail}", operation, status, detail);
            // 401/403 are OUR credentials and 429 is OUR quota: not the caller's fault.
            if (status is 401 or 403 or 429 || status >= 500 || status < 400)
                throw new BillingException(BillingFailure.Unavailable, "The billing system is unavailable.", ex);
            if (status == 404)
                throw new BillingException(BillingFailure.NotFound, "Not found.", ex);
            throw new BillingException(BillingFailure.Rejected,
                string.IsNullOrWhiteSpace(detail) ? "The billing system rejected the request." : detail, ex);
        }
    }

    private static string? ErrorText(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => null,
    };
}
