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
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Fronts every Maxio call for the subscription capability. Maxio is the system of record;
/// nothing is stored locally. The Maxio customer is linked to the shopper by
/// Customer.Reference = normalised user name (the only identity claim in the JWT).
/// </summary>
public class SubscriptionBillingService
{
    private const int MaxPlanPages = 20;
    private const int PlanPageSize = 200;

    // Every write goes out once: the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Microsoft.Extensions.Logging.ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        MaxioSettings settings,
        KeyedTurns turns,
        UserManager<ApplicationUser> userManager,
        Microsoft.Extensions.Logging.ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _turns = turns;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlansResult> ListPlansAsync(CancellationToken requestAborted) =>
        Read(ct => LoadPlansAsync(ct), requestAborted);

    private record PlanSet(IReadOnlyList<Product> Products, bool Complete);

    private async Task<PlanSet> LoadProductsAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);
            products.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PlanPageSize) { complete = true; break; }
        }
        return new PlanSet(products, complete);
    }

    private async Task<PlansResult> LoadPlansAsync(CancellationToken ct)
    {
        var set = await LoadProductsAsync(ct);
        var plans = set.Products
            .Where(p => !string.IsNullOrEmpty(p.Handle))
            .Select(p => new PlanDto(
                p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, "USD",
                p.Interval, p.IntervalUnit?.ToString(), p.RequireCreditCard == true))
            .ToList();
        return new PlansResult(plans, !set.Complete);
    }

    /// <summary>The plan handle must be one the product family currently offers.</summary>
    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var set = await LoadProductsAsync(ct);
        var product = set.Products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (product is null)
        {
            if (!set.Complete)
                throw new BillingException(503, "The plan catalog could not be fully read; try again.");
            throw new BillingException(422, $"'{handle}' is not an available plan.");
        }
        if (product.RequireCreditCard == true)
            throw new BillingException(422, $"Plan '{handle}' requires a payment method, which this API does not collect.");
        return product;
    }

    // ---------------------------------------------------------------- reads

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken requestAborted) =>
        Read(async ct =>
        {
            var customerId = await FindCustomerIdAsync(Reference(userName), ct);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, ct);
            return subs.Select(ToDto).ToList();
        }, requestAborted);

    // ---------------------------------------------------------------- subscribe

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle)
    {
        var key = Reference(userName);
        return Write(ct => _turns.TakeAsync(key, async () =>
        {
            var product = await RequireOfferedPlanAsync(planHandle, ct);

            var customerId = await EnsureCustomerAsync(userName, ct);

            // Repeat: already holds a live subscription on this plan -> that is the answer.
            var existing = FindLive(await ListSubscriptionsAsync(customerId, ct), product.Handle!);
            if (existing is not null)
            {
                _logger.LogInformation($"Subscribe repeat matched subscription {existing.Id}");
                return (ToDto(existing), false);
            }

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = product.Handle,
                            CustomerId = customerId,
                            // Plans need no card: bill by invoice (remittance) instead of failing to collect from a missing card.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, SendOnce, ct);
                var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                _logger.LogInformation($"Subscription {sub.Id} created on plan {product.Handle}");
                return (ToDto(sub), true);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var found = FindLive(await ListSubscriptionsAsync(customerId, ct), product.Handle!);
                if (found is not null) return (ToDto(found), false);
                throw;
            }
        }, ct));
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? newPlanHandle)
    {
        var key = Reference(userName);
        return Write(ct => _turns.TakeAsync(key, async () =>
        {
            var product = await RequireOfferedPlanAsync(newPlanHandle, ct);
            var (customerId, own) = await RequireOwnedAsync(key, subscriptionId, ct);

            if (IsLive(own) && own.Product?.Handle == product.Handle)
                return ToDto(own); // already on the requested plan
            if (!IsLive(own))
                throw new BillingException(422, "Only an active subscription can be switched.");

            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = product.Handle },
                        },
                    }, SendOnce, ct);
                var sub = migrated.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                _logger.LogInformation($"Subscription {subscriptionId} switched to {product.Handle}");
                return ToDto(sub);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || IsRefusal(ex))
            {
                var found = (await ListSubscriptionsAsync(customerId, ct))
                    .FirstOrDefault(s => s.Id == subscriptionId);
                if (found is not null && IsLive(found) && found.Product?.Handle == product.Handle)
                    return ToDto(found);
                throw;
            }
        }, ct));
    }

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId)
    {
        var key = Reference(userName);
        return Write(ct => _turns.TakeAsync(key, async () =>
        {
            var (customerId, own) = await RequireOwnedAsync(key, subscriptionId, ct);
            if (IsCanceled(own)) return ToDto(own); // already in the target state

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, ct);
                var sub = canceled.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                _logger.LogInformation($"Subscription {subscriptionId} canceled");
                return ToDto(sub);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || IsRefusal(ex))
            {
                var found = (await ListSubscriptionsAsync(customerId, ct))
                    .FirstOrDefault(s => s.Id == subscriptionId);
                if (found is not null && IsCanceled(found)) return ToDto(found);
                throw;
            }
        }, ct));
    }

    // ---------------------------------------------------------------- customer

    private static string Reference(string userName) => userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return resp.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = Reference(userName);
        var id = await FindCustomerIdAsync(reference, ct);
        if (id is not null) return id.Value;

        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new BillingException(401, "Unknown user.");
        var email = user.Email ?? user.UserName ?? reference;
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference,
                    },
                },
            }, SendOnce, ct);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex) || IsRefusal(ex))
        {
            // Exists / in progress / dropped call: the customer record is the proof.
            var found = await FindCustomerIdAsync(reference, ct);
            if (found is not null) return found.Value;
            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<(int CustomerId, Subscription Sub)> RequireOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(reference, ct);
        if (customerId is null) throw new BillingException(404, "Subscription not found.");
        var own = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        if (own is null) throw new BillingException(404, "Subscription not found.");
        return (customerId.Value, own);
    }

    // ---------------------------------------------------------------- state helpers

    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;

    private static bool IsLive(Subscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled
        && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate
        && s.State != SubscriptionState.TrialEnded;

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents is { } c ? c / 100m : null,
        s.State?.ToString(),
        s.NextAssessmentAt,
        s.CanceledAt);

    // ---------------------------------------------------------------- budget + error translation

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.RequestBudgetSeconds);

    /// <summary>Reads are cut short if the caller disconnects, and bounded by the budget.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try { return await call(cts.Token); }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException) { throw Translate(ex); }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>Writes run on the budget alone so a hang-up never cuts one after Maxio may have acted.</summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(Budget);
        try { return await call(cts.Token); }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException) { throw Translate(ex); }
        catch (OperationCanceledException)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome is unknown.");
        }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    /// <summary>A refusal that may mean "already exists / already in that state".</summary>
    private static bool IsRefusal(Exception ex) =>
        ex is ApiException a && (int)a.StatusCode is 409 or 422;

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return Refusal(e.StatusCode, e.Error.Match(m => string.Join("; ", m.Errors), raw => "Request refused."), ex);
            case ApiException<MigrateSubscriptionProductError> e:
                return Refusal(e.StatusCode, e.Error.Match(m => string.Join("; ", m.Errors), raw => "Request refused."), ex);
            case ApiException<CreateCustomerError> e:
                return Refusal(e.StatusCode, "The customer could not be created.", ex);
            case ApiException<CancelSubscriptionError> e:
                return Refusal(e.StatusCode, "The subscription could not be canceled.", ex);
            case ApiException e:
                if (e is ResponseDeserializationException && (int)e.StatusCode is >= 200 and < 300)
                    break;
                return Refusal(e.StatusCode, "The billing system refused the request.", ex);
            case SdkTimeoutException:
                _logger.LogError($"Maxio timeout: {ex.Message}");
                return new BillingException(504, "The billing system did not answer in time; the outcome is unknown.", ex);
            case SdkConnectionException:
                _logger.LogError($"Maxio unreachable: {ex.Message}");
                return new BillingException(502, "The billing system is unreachable; the outcome is unknown.", ex);
            case AuthSchemeException:
                _logger.LogError("Maxio credentials missing or rejected.");
                return new BillingException(502, "The billing system is unavailable.", ex);
        }
        _logger.LogError($"Unexpected Maxio failure: {ex.GetType().Name}");
        return new BillingException(502, "The billing system returned an unreadable response; the outcome is unknown.", ex);
    }

    private BillingException Refusal(HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning($"Maxio answered {code}: {message}");
        // Our credentials / our quota / provider faults are not the caller's fault.
        if (code is 401 or 403 or 429 or >= 500 or < 400)
            return new BillingException(502, "The billing system is unavailable.", inner);
        if (code == 404) return new BillingException(404, "Not found.", inner);
        return new BillingException(422, message, inner);
    }
}
