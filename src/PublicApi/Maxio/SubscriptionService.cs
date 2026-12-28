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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private const string CustomerReferencePrefix = "eshop-user:";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    public static string CustomerReference(string userName) => CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- plans

    public Task<PlansResult> GetPlansAsync(CancellationToken ct) =>
        Bounded(token => LoadPlans(token), ct, linkCaller: true);

    private async Task<PlansResult> LoadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct));

            foreach (var p in batch.Select(r => r.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, cents / 100m, cents,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (batch.Count < PageSize) { complete = true; break; }
        }
        return new PlansResult(plans, complete);
    }

    private async Task<PlanDto> RequirePlan(string handle, CancellationToken ct)
    {
        var result = await LoadPlans(ct);
        var plan = result.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (!result.IsComplete)
            throw new SubscriptionException(503, "The plan list could not be read completely; try again.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscribeResult> SubscribeAsync(string userName, string email, string? planHandle, CancellationToken ct) =>
        Bounded(async token =>
        {
            var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
            await RequirePlan(handle, token);

            var reference = CustomerReference(userName);
            var customerId = await EnsureCustomer(reference, userName, email, token);

            var created = false;
            var subscription = await _converge.Once($"sub:{reference}:{handle}",
                t => FindLiveSubscription(customerId, handle, t),
                async t =>
                {
                    var response = await Guard(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod),
                                },
                            },
                        }, cancellationToken: t));
                    created = true;
                    return response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Subscribe {Outcome}: subscription {SubscriptionId} plan {Plan} state {State}",
                created ? "created" : "already held", subscription.Id, handle, subscription.State?.Value);

            if (subscription.State?.Value is "failed_to_create" or "canceled" or "expired")
                throw new SubscriptionException(422, $"The subscription could not be activated (state '{subscription.State?.Value}').");
            return new SubscribeResult(ToDto(subscription), created);
        }, ct, linkCaller: false);

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "automatic" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Automatic,
            "prepaid" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Prepaid,
            "invoice" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
            _ => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
        };

    private async Task<int> EnsureCustomer(string reference, string userName, string email, CancellationToken ct)
    {
        var customer = await _converge.Once($"cust:{reference}",
            t => FindCustomer(reference, t),
            async t =>
            {
                var response = await Guard(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = userName,
                                LastName = "eShop customer",
                                Email = email,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: t));
                return response.Customer;
            }, ct);
        return customer.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Guard(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return string.Equals(response.Customer.Reference, reference, StringComparison.Ordinal) ? response.Customer : null;
        }
        catch (SubscriptionException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        var all = await ListForCustomer(customerId, ct);
        if (all.Subscriptions.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle) is { } match) return match;
        if (!all.Complete)
            throw new SubscriptionException(503, "Existing subscriptions could not be read completely; try again.");
        return null;
    }

    // ----------------------------------------------------------------- list

    public Task<SubscriptionsResult> ListAsync(string userName, CancellationToken ct) =>
        Bounded(async token =>
        {
            var customer = await FindCustomer(CustomerReference(userName), token);
            if (customer?.Id is not { } id) return new SubscriptionsResult([], true);
            var all = await ListForCustomer(id, token);
            return new SubscriptionsResult(all.Subscriptions.Select(ToDto).ToList(), all.Complete);
        }, ct, linkCaller: true);

    private async Task<(List<Subscription> Subscriptions, bool Complete)> ListForCustomer(int customerId, CancellationToken ct)
    {
        var found = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Guard(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize }, cancellationToken: ct));
            found.AddRange(batch.Select(b => b.Subscription).OfType<Subscription>());
            if (batch.Count < PageSize) return (found, true);
        }
        return (found, false);
    }

    // --------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "A plan handle is required.");
            planHandle = planHandle.Trim();

            var current = await ReadOwned(userName, subscriptionId, token);
            await RequirePlan(planHandle, token);

            if (current.Product?.Handle == planHandle && IsLive(current)) return ToDto(current);
            if (!IsLive(current))
                throw new SubscriptionException(409, $"The subscription is {current.State?.Value} and cannot be switched.");

            var migrated = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var s = (await Guard(() => _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t))).Subscription;
                    return s?.Product?.Handle == planHandle ? s : null;
                },
                async t =>
                {
                    var r = await Guard(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, cancellationToken: t));
                    return r.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Switched subscription {SubscriptionId} to plan {Plan}", subscriptionId, planHandle);
            return ToDto(migrated);
        }, ct, linkCaller: false);

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(async token =>
        {
            var current = await ReadOwned(userName, subscriptionId, token);
            if (current.State?.Value == "canceled") return ToDto(current);

            var canceled = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = (await Guard(() => _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t))).Subscription;
                    return s?.State?.Value == "canceled" ? s : null;
                },
                async t =>
                {
                    var r = await Guard(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t));
                    return r.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                }, token);

            _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
            return ToDto(canceled);
        }, ct, linkCaller: false);

    // -------------------------------------------------------------- helpers

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404.</summary>
    private async Task<Subscription> ReadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            s = (await Guard(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
        }
        catch (SubscriptionException ex) when (ex.StatusCode == 404)
        {
            s = null;
        }
        if (s is null || !string.Equals(s.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
        return s;
    }

    private static bool IsLive(Subscription s) => s.State?.Value is not (null or "canceled" or "expired" or "failed_to_create");

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle,
            s.Product?.Name,
            cents / 100m,
            cents,
            s.Product?.Interval,
            s.Product?.IntervalUnit?.Value,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    /// <summary>One budget for the whole call. A write never runs on the caller's abort token.</summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken caller, bool linkCaller)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested || !linkCaller)
        {
            throw new SubscriptionException(504, "Billing system did not answer in time.");
        }
    }

    /// <summary>The single place SDK failures become caller-facing failures.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri, detail);
            throw status switch
            {
                404 => new SubscriptionException(404, "Not found.", ex),
                401 or 403 or 429 => new SubscriptionException(503, "Billing system temporarily unavailable.", ex),
                409 => new SubscriptionException(409, detail ?? "Conflict.", ex),
                >= 400 and < 500 when ex is not ResponseDeserializationException =>
                    new SubscriptionException(422, detail ?? "The billing system rejected the request.", ex),
                _ => new SubscriptionException(502, "The billing system returned an unexpected response.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "Billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "Billing system unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(503, "Billing system temporarily unavailable.", ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                                                              && c.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<CreateCustomerError>:
                return "The customer could not be created.";
            default:
                return null;
        }
    }
}
