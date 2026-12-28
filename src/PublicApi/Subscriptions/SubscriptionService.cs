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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Caller caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Caller caller, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId);
}

/// <summary>
/// Subscriptions with Maxio Advanced Billing as the system of record: nothing is persisted locally.
/// Every write is settled against Maxio's own record (see <see cref="Converge"/>).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int PlanPageCeiling = 10;
    private const string CustomerReferencePrefix = "eshop-user-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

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

    // ---- reads -----------------------------------------------------------------------------------------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard(() => ReadWithBudget(ct, token => LoadPlansAsync(token)));

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Caller caller, CancellationToken ct) =>
        Guard(() => ReadWithBudget(ct, async token =>
        {
            var customer = await FindCustomerAsync(CustomerReference(caller), token);
            if (customer?.Id is not { } customerId) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId, token);
            return subs.Where(InConfiguredFamily).Select(ToDto).ToList();
        }));

    // ---- writes (run on the call budget only: a hang-up must not cut a write Maxio is carrying out) ------

    public Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle) =>
        Guard(() => WriteWithBudget(async ct =>
        {
            await RequireOfferedPlanAsync(planHandle, ct);
            var reference = CustomerReference(caller);

            var customer = await _converge.Once("customer:" + reference,
                token => FindCustomerAsync(reference, token),
                async token =>
                {
                    var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = caller.FirstName,
                                LastName = caller.LastName,
                                Email = caller.Email,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: token);
                    return created.Customer;
                }, ct);

            var customerId = customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Upstream,
                "Billing provider returned a customer without an id.");

            var subscription = await _converge.Once("subscription:" + reference + ":" + planHandle,
                async token => (await ListSubscriptionsAsync(customerId, token))
                    .FirstOrDefault(s => IsLive(s) && HandleEquals(s, planHandle)),
                async token =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No card is captured by this flow: bill by invoice instead of an automatic charge.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, cancellationToken: token);
                    return created.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream,
                        "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Subscribed user {UserKey} to {Plan}: subscription {SubscriptionId} is {State}",
                caller.UserKey, planHandle, subscription.Id, subscription.State?.Value);
            return ToDto(subscription);
        }));

    public Task<SubscriptionDto> SwitchAsync(Caller caller, int subscriptionId, string planHandle) =>
        Guard(() => WriteWithBudget(async ct =>
        {
            await RequireOfferedPlanAsync(planHandle, ct);
            var current = await RequireOwnedAsync(caller, subscriptionId, ct);

            if (HandleEquals(current, planHandle)) return ToDto(current); // repeat: already there
            if (!IsLive(current))
                throw new SubscriptionException(SubscriptionFailure.Conflict,
                    "Only an active subscription can be moved to another plan.");

            Subscription result;
            try
            {
                var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = planHandle,
                                PreservePeriod = true
                            }
                        }
                    }, cancellationToken: ct);
                result = migrated.Subscription ?? current;
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException
                                       || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest })
            {
                var landed = (await ReadSubscriptionAsync(subscriptionId, ct));
                if (landed is null || !HandleEquals(landed, planHandle)) throw;
                result = landed;
            }

            _logger.LogInformation("Switched subscription {SubscriptionId} of {UserKey} to {Plan}",
                subscriptionId, caller.UserKey, planHandle);
            return ToDto(result);
        }));

    public Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId) =>
        Guard(() => WriteWithBudget(async ct =>
        {
            var current = await RequireOwnedAsync(caller, subscriptionId, ct);
            if (current.State == SubscriptionState.Canceled) return ToDto(current); // repeat

            Subscription result;
            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
                result = canceled.Subscription ?? current;
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException
                                       || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest })
            {
                var landed = await ReadSubscriptionAsync(subscriptionId, ct);
                if (landed is null || landed.State != SubscriptionState.Canceled) throw;
                result = landed;
            }

            _logger.LogInformation("Canceled subscription {SubscriptionId} of {UserKey}", subscriptionId, caller.UserKey);
            return ToDto(result);
        }));

    // ---- Maxio reads -----------------------------------------------------------------------------------

    private async Task<PlanCatalog> LoadPlansAsync(CancellationToken ct)
    {
        var catalog = new PlanCatalog();
        for (var page = 1; page <= PlanPageCeiling; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize
                }, cancellationToken: ct);

            foreach (var p in products.Select(r => r.Product).Where(p => p?.Handle is not null && p.ArchivedAt is null))
            {
                catalog.Plans.Add(new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Price = p.PriceInCents is { } c ? c / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (products.Count < PlanPageSize) return catalog;
        }

        catalog.IsTruncated = true;
        return catalog;
    }

    /// <summary>A handle supplied by a caller must be one the configured family offers.</summary>
    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.InvalidRequest, "A plan handle is required.");
        var catalog = await LoadPlansAsync(ct);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (catalog.IsTruncated)
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The plan catalog could not be read completely.");
        throw new SubscriptionException(SubscriptionFailure.InvalidRequest, $"Plan '{planHandle}' is not offered.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return customer is not null && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // only a genuine "no such reference" is an absence
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _logger.LogWarning(ex, "Could not re-read subscription {SubscriptionId} while settling a write", subscriptionId);
            return null;
        }
    }

    /// <summary>The id must be one of the caller's own subscriptions; otherwise answer "not found".</summary>
    private async Task<Subscription> RequireOwnedAsync(Caller caller, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(caller), ct);
        if (customer?.Id is { } customerId)
        {
            var owned = (await ListSubscriptionsAsync(customerId, ct))
                .FirstOrDefault(s => s.Id == subscriptionId && InConfiguredFamily(s));
            if (owned is not null) return owned;
        }
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---- helpers ---------------------------------------------------------------------------------------

    private static string CustomerReference(Caller caller) => CustomerReferencePrefix + caller.UserKey;

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static bool HandleEquals(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private bool InConfiguredFamily(Subscription s)
    {
        if (s.Product is null) return false;
        var family = s.Product.ProductFamily?.Handle;
        return family is null || string.Equals(family, _settings.ProductFamilyHandle, StringComparison.Ordinal);
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Price = cents is { } c ? c / 100m : null,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt
        };
    }

    private static async Task<T> ReadWithBudget<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return await call(cts.Token);
    }

    private static async Task<T> WriteWithBudget<T>(Func<CancellationToken, Task<T>> call)
    {
        using var cts = new CancellationTokenSource(Budget);
        return await call(cts.Token);
    }

    /// <summary>The single place SDK failures become caller-safe failures.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing provider timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing provider unreachable");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing provider credentials are missing or were not applied");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider is not available.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var detail = ProviderDetail(ex);
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}",
            (int)ex.StatusCode, ex.Method, ex.RequestUri?.AbsolutePath, detail);
        var code = (int)ex.StatusCode;
        return code switch
        {
            401 or 403 => new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider is not available.", ex),
            429 => new SubscriptionException(SubscriptionFailure.Unavailable, "Temporarily unavailable, try again shortly.", ex),
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.", ex),
            >= 400 and < 500 => new SubscriptionException(SubscriptionFailure.Rejected,
                string.IsNullOrEmpty(detail) ? "The billing provider rejected the request." : detail, ex),
            _ => new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider failed to process the request.", ex)
        };
    }

    private static string ProviderDetail(ApiException ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<CreateCustomerError> e
                when e.Error.TryGetCustomerErrorResponseModel(out var customerError) && customerError is not null:
                return "The billing provider rejected the customer details.";
        }
        return list is null ? "" : string.Join("; ", list.Errors);
    }
}
