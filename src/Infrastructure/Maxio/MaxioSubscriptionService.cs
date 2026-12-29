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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private const int SUBSCRIPTION_LIST_CAP_HINT = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _options = options.Value;
        _logger = logger;
    }

    private static string CustomerReference(SubscriberIdentity u) => $"eshop-user:{u.UserId}";

    // ---------- plans ----------

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run(ct, async token => (IReadOnlyList<SubscriptionPlanDto>)(await LoadPlans(token)).Select(ToPlan).ToList());

    private async Task<List<Product>> LoadPlans(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null && !string.IsNullOrEmpty(p.Handle))!);
            if (batch.Count < PER_PAGE) return all;
        }
        throw new SubscriptionException(SubscriptionFailure.CatalogIncomplete, "The plan catalog is too large to be listed completely.");
    }

    // ---------- subscribe ----------

    public Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity user, string planHandle, CancellationToken ct) =>
        Run(CancellationToken.None, async token =>
        {
            if (string.IsNullOrWhiteSpace(user.Email))
                throw new SubscriptionException(SubscriptionFailure.Invalid, "The signed-in user has no e-mail address.");
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(SubscriptionFailure.Invalid, "A plan handle is required.");

            // Invariant: only plans the family listing offers.
            var plans = await LoadPlans(token);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
                throw new SubscriptionException(SubscriptionFailure.Invalid, "That plan is not available.");

            var customer = await EnsureCustomer(user, token);
            var customerId = customer.Id!.Value;

            // One turn per user: a double click on two plans cannot interleave.
            var sub = await _converge.Once($"subscribe:{user.UserId}:{plan.Handle}",
                find: async t => (await LiveFor(customerId, plan.Handle!, t))?.Subscription,
                write: async t =>
                {
                    var existing = await ListCustomerSubs(customerId, t);
                    var generation = existing.Count(s => s.Product?.Handle == plan.Handle);
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // No card is captured here; Maxio refuses a paid plan without a payment method unless
                                // the subscription is invoiced (remittance).
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                                Reference = $"eshop-sub:{user.UserId}:{plan.Handle}:{generation}",
                            }
                        }
                    }, NoRetry, t);
                    return created.Subscription!;
                }, token);
            _logger.LogInformation("Subscription {SubscriptionId} on plan {Plan} for user {UserId} is {State}", sub.Id, plan.Handle, user.UserId, sub.State?.Value);
            return ToDto(sub);
        });

    private async Task<Customer> EnsureCustomer(SubscriberIdentity user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await _converge.Once($"customer:{reference}",
            find: async t => await FindCustomer(reference, t),
            write: async t =>
            {
                var local = user.Email.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            Email = user.Email,
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Reference = reference,
                        }
                    }
                }, NoRetry, t);
                return created.Customer;
            }, ct);
        if (customer.Id is null)
            throw new SubscriptionException(SubscriptionFailure.Gateway, "The billing system returned a customer without an id.");
        return customer;
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubs(int customerId, CancellationToken ct)
    {
        var r = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return r.Select(x => x.Subscription).Where(s => s is not null).ToList()!;
    }

    private async Task<SubscriptionResponse?> LiveFor(int customerId, string planHandle, CancellationToken ct)
    {
        var live = (await ListCustomerSubs(customerId, ct)).FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s));
        return live is null ? null : new SubscriptionResponse { Subscription = live };
    }

    private static bool IsLive(Subscription s) =>
        s.State is not null && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    // ---------- list ----------

    public Task<SubscriptionListResult> ListSubscriptionsAsync(SubscriberIdentity user, CancellationToken ct) =>
        Run(ct, async token =>
        {
            var result = new SubscriptionListResult();
            var customer = await FindCustomer(CustomerReference(user), token);
            if (customer?.Id is null) return result;
            var subs = await ListCustomerSubs(customer.Id.Value, token);
            result.Subscriptions = subs.Where(InFamily).Select(ToDto).ToList();
            // The record has no paging member; a list as long as the provider's usual page may be cut short.
            result.Truncated = subs.Count >= SUBSCRIPTION_LIST_CAP_HINT;
            return result;
        });

    // ---------- switch / cancel ----------

    public Task<SubscriptionDto> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(CancellationToken.None, async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(SubscriptionFailure.Invalid, "A plan handle is required.");
            var current = await ReadOwned(user, subscriptionId, token);
            var plans = await LoadPlans(token);
            if (!plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
                throw new SubscriptionException(SubscriptionFailure.Invalid, "That plan is not available.");

            var result = await _converge.Once($"switch:{subscriptionId}",
                find: async t =>
                {
                    var s = (await ReadSub(subscriptionId, t)).Subscription;
                    return s?.Product?.Handle == planHandle && IsLive(s) ? s : null;
                },
                write: async t =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, NoRetry, t);
                    return r.Subscription!;
                }, token);
            _logger.LogInformation("Subscription {SubscriptionId} of user {UserId} moved to plan {Plan}", subscriptionId, user.UserId, planHandle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken ct) =>
        Run(CancellationToken.None, async token =>
        {
            await ReadOwned(user, subscriptionId, token);
            var result = await _converge.Once($"cancel:{subscriptionId}",
                find: async t =>
                {
                    var s = (await ReadSub(subscriptionId, t)).Subscription;
                    return s?.State == SubscriptionState.Canceled ? s : null;
                },
                write: async t =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, t);
                    return r.Subscription!;
                }, token);
            _logger.LogInformation("Subscription {SubscriptionId} of user {UserId} canceled", subscriptionId, user.UserId);
            return ToDto(result);
        });

    private async Task<SubscriptionResponse> ReadSub(int id, CancellationToken ct) =>
        await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);

    private async Task<Subscription> ReadOwned(SubscriberIdentity user, int id, CancellationToken ct)
    {
        Subscription? s;
        try { s = (await ReadSub(id, ct)).Subscription; }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { s = null; }
        if (s is null || s.Customer?.Reference != CustomerReference(user) || !InFamily(s))
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        return s;
    }

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.Ordinal);

    // ---------- mapping ----------

    private static SubscriptionPlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!, Name = p.Name ?? p.Handle!, Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0, Interval = p.Interval, IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? string.Empty,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        State = s.State?.Value ?? string.Empty,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------- error boundary & budget ----------

    private async Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await body(cts.Token); }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.");
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw Translate(ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Gateway, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new SubscriptionException(SubscriptionFailure.Gateway, "The billing system is not available.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Detail(ex);
        _logger.LogWarning("Maxio refused {Method} (HTTP {Status}): {Detail}", ex.Method, status, detail);
        return status switch
        {
            401 or 403 => new SubscriptionException(SubscriptionFailure.Gateway, "The billing system is not available.", ex),
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found in the billing system.", ex),
            429 => new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is busy, try again shortly.", ex),
            >= 400 and < 500 => new SubscriptionException(SubscriptionFailure.Invalid, detail ?? "The billing system rejected the request.", ex),
            _ => new SubscriptionException(SubscriptionFailure.Gateway, "The billing system failed to process the request.", ex),
        };
    }

    /// <summary>Caller-safe text taken from the typed error body of the operation that failed.</summary>
    private static string? Detail(ApiException ex)
    {
        static string? FromList(ErrorListResponseModel? m) => m is null ? null : string.Join(" ", m.Errors);
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): return FromList(m);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m): return FromList(m);
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var c):
                return c.Errors is null ? null : "Customer data was rejected.";
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out _):
                return "The subscription cannot be canceled.";
            default: return null;
        }
    }
}
