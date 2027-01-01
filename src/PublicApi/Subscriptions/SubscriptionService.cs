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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts the Maxio SDK. Maxio is the system of record; nothing is persisted locally.
/// Every SDK failure leaves this class as a <see cref="SubscriptionException"/> with a caller-safe message.
/// </summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    // Writes go out once: the app (not the SDK) owns retries and reconciles by re-reading.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Fixed striped locks: flat memory however many users come.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    // ---------- Plans ----------

    public Task<PlanList> ListPlansAsync(CancellationToken requestAborted) =>
        Run(true, requestAborted, ct => ListPlansCoreAsync(ct));

    private async Task<PlanList> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family not found for the configured handle");
                throw new SubscriptionException(502, "The plan catalog is not available.", ex);
            }
            foreach (var p in items)
            {
                var product = p.Product;
                if (product?.Handle is null || product.ArchivedAt is not null) continue;
                plans.Add(new PlanDto(product.Handle, product.Name, product.Description, product.PriceInCents,
                    product.Interval, product.IntervalUnit?.Value));
            }
            if (items.Count < PerPage) break;
        }
        return new PlanList(plans, truncated);
    }

    // ---------- Reads ----------

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string username, CancellationToken requestAborted) =>
        Run(true, requestAborted, async ct =>
        {
            var customer = await FindCustomerAsync(username, ct);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customer.Id.Value, ct);
            return subs.Select(ToDto).ToList();
        });

    // ---------- Subscribe ----------

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        string username, string planHandle, string? firstName, string? lastName, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");

        return Run(false, requestAborted, async ct =>
        {
            await RequireOfferedPlanAsync(planHandle, ct);
            using var _ = await LockAsync(username, ct);

            var customerId = await EnsureCustomerAsync(username, firstName, lastName, ct);
            var existing = (await ListSubscriptionsAsync(customerId, ct))
                .FirstOrDefault(s => IsLive(s) && HandleOf(s) == planHandle);
            if (existing is not null) return (ToDto(existing), false);

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no card on file: bill by invoice instead of card-on-file collection.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, NoRetry, ct);
                if (response.Subscription is null)
                    throw new SubscriptionException(502, "Subscription service returned an unreadable response.");
                return (ToDto(response.Subscription), true);
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new SubscriptionException(422, ErrorText(ex.Error, "Maxio refused the subscription."), ex);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                // The write may have landed: the user's live subscription to this plan is the truth.
                var held = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => IsLive(s) && HandleOf(s) == planHandle);
                if (held is not null) return (ToDto(held), true);
                throw;
            }
        });
    }

    // ---------- Switch ----------

    public Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string planHandle, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");

        return Run(false, requestAborted, async ct =>
        {
            await RequireOfferedPlanAsync(planHandle, ct);
            using var _ = await LockAsync(username, ct);

            var sub = await RequireOwnedAsync(username, subscriptionId, ct);
            if (!IsLive(sub))
                throw new SubscriptionException(409, "The subscription is no longer active.");
            if (HandleOf(sub) == planHandle) return ToDto(sub);

            try
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, NoRetry, ct);
                return response.Subscription is null ? ToDto(await ReadAsync(subscriptionId, ct)) : ToDto(response.Subscription);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new SubscriptionException(422, ErrorText(ex.Error, "Maxio refused the plan change."), ex);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var now = await ReadAsync(subscriptionId, ct);
                if (HandleOf(now) == planHandle) return ToDto(now);
                throw;
            }
        });
    }

    // ---------- Cancel ----------

    public Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken requestAborted) =>
        Run(false, requestAborted, async ct =>
        {
            using var _ = await LockAsync(username, ct);

            var sub = await RequireOwnedAsync(username, subscriptionId, ct);
            if (!IsLive(sub)) return ToDto(sub);

            try
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, ct);
                return response.Subscription is null ? ToDto(await ReadAsync(subscriptionId, ct)) : ToDto(response.Subscription);
            }
            catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var now = await ReadAsync(subscriptionId, ct);
                if (!IsLive(now)) return ToDto(now);
                throw new SubscriptionException(422, "Maxio refused the cancellation.", ex);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var now = await ReadAsync(subscriptionId, ct);
                if (!IsLive(now)) return ToDto(now);
                throw;
            }
        });

    // ---------- Helpers ----------

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var plans = await ListPlansCoreAsync(ct);
        if (plans.Plans.All(p => p.Handle != planHandle))
            throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string username, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string username, string? firstName, string? lastName, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(username, ct);
        if (customer?.Id is null)
        {
            var local = username.Split('@')[0];
            var email = username.Contains('@') ? username : $"{Sanitize(local)}@example.com";
            try
            {
                customer = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(firstName) ? local : firstName!,
                            LastName = string.IsNullOrWhiteSpace(lastName) ? "-" : lastName!,
                            Email = email,
                            Reference = username,
                        }
                    }
                }, NoRetry, ct)).Customer;
            }
            catch (Exception ex) when (ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } || IsAmbiguous(ex))
            {
                // Possibly created by a racing request or by this one: find again.
                customer = await FindCustomerAsync(username, ct);
                if (customer?.Id is null) throw;
            }
        }
        return customer?.Id ?? throw new SubscriptionException(502, "Customer could not be established.");
    }

    private static string Sanitize(string s)
    {
        var clean = new string(s.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return clean.Length == 0 ? "user" : clean;
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return r.Subscription ?? throw new SubscriptionException(502, "Subscription service returned an unreadable response.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>The caller's own subscription, or 404 — never reveals other users' subscriptions.</summary>
    private async Task<Subscription> RequireOwnedAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(username, ct);
        if (customer?.Id is null) throw new SubscriptionException(404, "Subscription not found.");
        var sub = await ReadAsync(subscriptionId, ct);
        if (sub.Customer?.Id != customer.Id) throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    // Held = not ended. Canceled/expired/failed subscriptions are history.
    private static bool IsLive(Subscription s) =>
        s.State is null || (s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
                            && s.State != SubscriptionState.FailedToCreate);

    private static string? HandleOf(Subscription s) => s.Product?.Handle;

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.State?.Value, s.NextAssessmentAt);

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException || ex is ResponseDeserializationException { StatusCode: < (HttpStatusCode)300 }
        || ex is ApiException { StatusCode: >= (HttpStatusCode)500 };

    private static string ErrorText(ApiError error, string fallback)
    {
        if (error is CreateSubscriptionError c && c.TryGetErrorListResponseModel(out var a) && a.Errors.Count > 0) return string.Join(" ", a.Errors);
        if (error is MigrateSubscriptionProductError m && m.TryGetErrorListResponseModel(out var b) && b.Errors.Count > 0) return string.Join(" ", b.Errors);
        return fallback;
    }

    private static async Task<IDisposable> LockAsync(string username, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(username) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>Total call budget + single translation of SDK failures. Writes ignore the caller's hang-up.</summary>
    private async Task<T> Run<T>(bool isRead, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && isRead) { throw; }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "The subscription service timed out.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(504, "The billing service timed out.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new SubscriptionException(502, "The billing service is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or unusable");
                return new SubscriptionException(502, "The billing service is unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri?.AbsolutePath);
                if (status is 401 or 403 or 429 || status < 400 || status >= 500)
                    return new SubscriptionException(status == 429 ? 503 : 502, "The billing service is unavailable.", ex);
                return new SubscriptionException(status == 404 ? 404 : status, "The billing service rejected the request.", ex);
            default:
                return new SubscriptionException(502, "The billing service failed.", ex);
        }
    }
}
