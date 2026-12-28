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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _converge = converge;
        _userManager = userManager;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------------

    public Task<ListSubscriptionPlansResponse> ListPlansAsync(Guid correlationId, CancellationToken ct) =>
        Run("list-plans", write: false, ct, async token =>
        {
            var (plans, truncated) = await GetPlansAsync(token);
            return new ListSubscriptionPlansResponse(correlationId) { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run("subscribe", write: true, ct, async token =>
        {
            var user = await RequireUser(userName);
            var plan = await RequirePlanAsync(planHandle, token);   // invariant: handle must be one the family offers

            var customerRef = CustomerReference(user);
            var customer = await _converge.Once("cust:" + customerRef,
                t => FindCustomerAsync(customerRef, t),
                t => CreateCustomerAsync(user, customerRef, t), token);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");

            var baseRef = $"eshop-sub:{user.Id}:{plan.Handle}";
            var subscription = await _converge.Once("sub:" + baseRef,
                async t => (await FindLiveByReferenceAsync(customerId, baseRef, plan.Handle!, t)).Live,
                async t =>
                {
                    // Every earlier subscription keeps its reference at the provider (cancelled, or switched away), so a new one takes the next generation.
                    var (_, taken) = await FindLiveByReferenceAsync(customerId, baseRef, plan.Handle!, t);
                    var reference = taken == 0 ? baseRef : $"{baseRef}:{taken}";
                    var response = await CreateWithoutPaymentMethodAsync(plan.Handle!, customerId, reference, t);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }, token);

            _logger.LogInformation("Subscribe {Plan} -> subscription {SubscriptionId} state {State}", plan.Handle, subscription.Id, subscription.State?.Value);
            return ToDto(subscription);
        });

    public Task<List<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run("my-subscriptions", write: false, ct, async token =>
        {
            var user = await RequireUser(userName);
            var customer = await FindCustomerAsync(CustomerReference(user), token);
            if (customer?.Id is not int customerId) return new List<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token);
            return subs.Select(s => s.Subscription).Where(s => s is not null).Select(s => ToDto(s!)).ToList();
        });

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("switch", write: true, ct, async token =>
        {
            var user = await RequireUser(userName);
            await RequireOwnedAsync(user, subscriptionId, token);
            var plan = await RequirePlanAsync(planHandle, token);

            var current = await ReadAsync(subscriptionId, token);
            if (current.Product?.Handle == plan.Handle) return ToDto(current);   // already there: success

            try
            {
                var migrated = await MigrateAsync(subscriptionId, plan.Handle!, preservePeriod: true, token);
                return ToDto(migrated);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                _logger.LogWarning("Migrate with preserve_period refused ({Detail}); retrying without it", Detail(ex.Error));
                try
                {
                    return ToDto(await MigrateAsync(subscriptionId, plan.Handle!, preservePeriod: false, token));
                }
                catch (Exception inner) when (inner is SdkConnectionException || inner is ApiException)
                {
                    return await SettleSwitchAsync(subscriptionId, plan.Handle!, inner, token);
                }
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                return await SettleSwitchAsync(subscriptionId, plan.Handle!, ex, token);
            }
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run("cancel", write: true, ct, async token =>
        {
            var user = await RequireUser(userName);
            var current = await RequireOwnedAsync(user, subscriptionId, token);
            if (IsDead(current)) return ToDto(current);   // already no longer active: success

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: token);
                if (canceled.Subscription is { } s && IsDead(s)) return ToDto(s);
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                _logger.LogWarning("Cancel of subscription {SubscriptionId} did not confirm ({Kind}); re-reading", subscriptionId, ex.GetType().Name);
                var reread = await ReadAsync(subscriptionId, token);
                if (IsDead(reread)) return ToDto(reread);
                throw;
            }
            var after = await ReadAsync(subscriptionId, token);
            if (IsDead(after)) return ToDto(after);
            throw new SubscriptionException(502, "Cancellation could not be confirmed.");
        });

    // ---- Maxio helpers -----------------------------------------------------------------------------------

    private async Task<(List<Product> Plans, bool Truncated)> GetPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p?.Handle))!);
            if (batch.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, truncated) = await GetPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new SubscriptionException(503, "Plan catalog could not be fully read; try again.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user:{user.Id}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;   // only a 404 is absence; anything else propagates
        }
    }

    private async Task<Customer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : $"{user.Id}@users.eshop.invalid";
        var first = email.Split('@')[0];
        var response = await _client.Customers.CreateCustomer(
            new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                },
            }, cancellationToken: ct);
        return response.Customer;
    }

    private static bool IsDead(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    /// <summary>Live subscription on this plan carrying the key (any generation), and how many subscriptions already use the key (next generation).</summary>
    private async Task<(Subscription? Live, int Taken)> FindLiveByReferenceAsync(int customerId, string baseRef, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        Subscription? live = null;
        var taken = 0;
        foreach (var s in subs.Select(r => r.Subscription))
        {
            if (s?.Reference is not { } r) continue;
            if (r != baseRef && !r.StartsWith(baseRef + ":", StringComparison.Ordinal)) continue;
            taken++;
            if (IsDead(s) || s.Product?.Handle != planHandle) continue;
            live ??= s;
        }
        return (live, taken);
    }

    /// <summary>
    /// The plans need no stored payment method, so the subscription is collected by remittance (Relationship
    /// Invoicing sites) or invoice (statement sites). The site's architecture is not readable through the
    /// SDK, so the other value is tried when Maxio refuses the first with a 422; a refused create leaves nothing behind.
    /// </summary>
    private async Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateWithoutPaymentMethodAsync(string planHandle, int customerId, string reference, CancellationToken ct)
    {
        var methods = new[] { CollectionMethod.Remittance, CollectionMethod.Invoice };
        for (var i = 0; ; i++)
        {
            try
            {
                return await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = reference,
                                PaymentCollectionMethod = methods[i],
                            },
                        },
                    }, cancellationToken: ct);
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity && i < methods.Length - 1)
            {
                _logger.LogWarning("Create with collection method {Method} refused ({Detail}); trying the next", methods[i].Value,
                    ex.Error.TryGetErrorListResponseModel(out var m) ? Join(m) : null);
            }
        }
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
    }

    /// <summary>Reads the subscription and proves it belongs to the caller's customer; otherwise 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(404, "Subscription not found.");
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer?.Id is not int customerId) throw notFound;
        Subscription sub;
        try { sub = await ReadAsync(subscriptionId, ct); }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { throw notFound; }
        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    private async Task<Subscription> MigrateAsync(int subscriptionId, string handle, bool preservePeriod, CancellationToken ct)
    {
        var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = subscriptionId,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
                },
            }, cancellationToken: ct);
        return r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
    }

    private async Task<SubscriptionDto> SettleSwitchAsync(int subscriptionId, string handle, Exception cause, CancellationToken ct)
    {
        _logger.LogWarning("Switch of subscription {SubscriptionId} did not confirm ({Kind}); re-reading", subscriptionId, cause.GetType().Name);
        var current = await ReadAsync(subscriptionId, ct);
        if (current.Product?.Handle == handle) return ToDto(current);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
        return null!;
    }

    private async Task<ApplicationUser> RequireUser(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    // ---- mapping -----------------------------------------------------------------------------------------

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value ?? "unknown",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ---- budget + error translation ----------------------------------------------------------------------

    /// <summary>
    /// One home for the total budget. Reads also stop when the caller hangs up; writes run on the budget alone
    /// so a hang-up cannot cut a write the provider may already be carrying out.
    /// </summary>
    private async Task<T> Run<T>(string operation, bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && !write) { throw; }
        catch (Exception ex)
        {
            throw Translate(operation, ex);
        }
    }

    private SubscriptionException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return Refusal(operation, e, e.Error.TryGetErrorListResponseModel(out var m1) ? Join(m1) : null);
            case ApiException<MigrateSubscriptionProductError> e:
                return Refusal(operation, e, e.Error.TryGetErrorListResponseModel(out var m2) ? Join(m2) : null);
            case ApiException<CreateCustomerError> e:
                return Refusal(operation, e, null);
            case ApiException<CancelSubscriptionError> e:
                return Refusal(operation, e, null);
            case ResponseDeserializationException e:
                _logger.LogError(e, "{Operation}: unreadable provider response (HTTP {Status})", operation, (int)e.StatusCode);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", e);
            case ApiException e:
                return Refusal(operation, e, null);
            case SdkTimeoutException e:
                _logger.LogWarning(e, "{Operation}: billing provider timed out", operation);
                return new SubscriptionException(503, "The billing provider did not answer in time.", e) { RetryAfterSeconds = 5 };
            case SdkConnectionException e:
                _logger.LogWarning(e, "{Operation}: billing provider unreachable", operation);
                return new SubscriptionException(503, "The billing provider is unreachable.", e) { RetryAfterSeconds = 5 };
            case AuthSchemeException e:
                _logger.LogError(e, "{Operation}: billing credentials missing or rejected", operation);
                return new SubscriptionException(502, "Billing provider unavailable.", e);
            case OperationCanceledException e:
                _logger.LogWarning("{Operation}: call budget exhausted", operation);
                return new SubscriptionException(503, "The billing provider did not answer in time.", e) { RetryAfterSeconds = 5 };
            default:
                _logger.LogError(ex, "{Operation}: unexpected failure", operation);
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }

    private SubscriptionException Refusal(string operation, ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("{Operation}: billing provider answered HTTP {Status}. {Detail}", operation, status, detail);
        return status switch
        {
            401 or 403 => new SubscriptionException(502, "Billing provider unavailable.", ex),
            429 => new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex) { RetryAfterSeconds = 5 },
            404 => new SubscriptionException(404, "Not found.", ex),
            422 => new SubscriptionException(422, "The billing provider rejected the request.", ex),
            >= 400 and < 500 => new SubscriptionException(502, "The billing provider rejected the request.", ex),
            _ => new SubscriptionException(502, "Billing provider unavailable.", ex),
        };
    }

    private static string Join(ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static string? Detail(MigrateSubscriptionProductError e) => e.TryGetErrorListResponseModel(out var m) ? Join(m) : null;
}
