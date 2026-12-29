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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(CallerIdentity caller, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(CallerIdentity caller, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(CallerIdentity caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Subscription billing on top of Maxio (system of record). Every Maxio failure leaves this class
/// as a <see cref="SubscriptionException"/> carrying a caller-safe HTTP status.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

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

    // ---------------------------------------------------------------- reads

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            var (products, truncated) = await ReadFamilyProductsAsync(token);
            var plans = products
                .Select(p => new PlanDto(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0,
                    (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value))
                .ToList();
            return new PlanList(plans, truncated);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(CallerIdentity caller, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(true, ct, async token =>
        {
            var customer = await FindCustomerAsync(caller.Key, token);
            if (customer?.Id is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customer.Id.Value, token);
            return subs.Select(ToDto).ToList();
        });

    // --------------------------------------------------------------- writes

    public Task<SubscriptionDto> SubscribeAsync(CallerIdentity caller, string planHandle, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            planHandle = await RequireOfferedAsync(planHandle, token);

            var customer = await _converge.Once("customer:" + caller.Key,
                t => FindCustomerAsync(caller.Key, t),
                async t => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = caller.FirstName,
                            LastName = caller.LastName,
                            Email = caller.Email,
                            Reference = caller.Key,
                        }
                    }
                }, cancellationToken: t)).Customer,
                token);
            var customerId = customer.Id ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned an invalid customer.");

            // Maxio keeps a subscription reference unique forever, so a re-subscribe after a cancel needs a new one:
            // the reference carries a per-(customer, plan) sequence. The find is by plan, not reference, so a repeat
            // converges on the live subscription; two instances racing both pick the same sequence and Maxio refuses the loser.
            var prefix = $"eshop:{caller.Key}:{planHandle}";
            var sub = await _converge.Once("subscription:" + prefix,
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)),
                async t =>
                {
                    var existing = await ListSubscriptionsAsync(customerId, t);
                    var reference = $"{prefix}:{existing.Count(s => s.Reference?.StartsWith(prefix + ":", StringComparison.Ordinal) == true) + 1}";
                    return (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = reference,
                                // paid plans need a payment method unless collected by remittance (no card capture / 3-DS)
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            }
                        }
                    }, cancellationToken: t)).Subscription
                        ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned no subscription.");
                },
                token);

            _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerId} on plan {Plan} is {State}",
                sub.Id, customerId, planHandle, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(CallerIdentity caller, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            planHandle = await RequireOfferedAsync(planHandle, token);
            await RequireOwnedAsync(caller, subscriptionId, token);

            var sub = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) ? s : null;
                },
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned no subscription."),
                token);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            await RequireOwnedAsync(caller, subscriptionId, token);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s.State == "canceled" ? s : null;
                },
                async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned no subscription."),
                token);

            _logger.LogInformation("Subscription {SubscriptionId} is {State}", subscriptionId, sub.State?.Value);
            return ToDto(sub);
        });

    // -------------------------------------------------------------- helpers

    private async Task<(List<Product> Products, bool Truncated)> ReadFamilyProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            foreach (var item in result)
            {
                var p = item.Product;
                if (!string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null) all.Add(p);
            }
            if (result.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    // Offered set: the configured family's non-archived products, read from Maxio on every call.
    private async Task<string> RequireOfferedAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "planHandle is required.");
        planHandle = planHandle.Trim();
        var (products, truncated) = await ReadFamilyProductsAsync(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (match is not null) return match.Handle!;
        if (truncated)
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Plan catalog could not be fully read; try again.");
        throw new SubscriptionException(HttpStatusCode.BadRequest, $"Plan '{planHandle}' is not offered.");
    }

    // The id must be listed under the caller's own customer; unknown and foreign ids look identical.
    private async Task RequireOwnedAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(caller.Key, ct);
        if (customer?.Id is not null)
        {
            var subs = await ListSubscriptionsAsync(customer.Id.Value, ct);
            if (subs.Any(s => s.Id == subscriptionId)) return;
        }
        throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = response.Customer;
            return string.Equals(c.Reference, reference, StringComparison.OrdinalIgnoreCase) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned no subscription.");
    }

    private static bool IsLive(Subscription s) =>
        s.State is { } st && st != "canceled" && st != "expired" && st != "failed_to_create" && st != "trial_ended";

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents,
        s.ProductPriceInCents / 100m,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    /// <summary>One total budget per call (reads follow the request; writes outlive a hang-up) and one failure mapping.</summary>
    private async Task<T> Run<T>(bool isRead, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(isRead ? requestAborted : CancellationToken.None);
        cts.CancelAfter(isRead ? ReadBudget : WriteBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "Billing provider did not answer in time.");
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
                _logger.LogWarning(ex, "Maxio call timed out");
                return new SubscriptionException(HttpStatusCode.GatewayTimeout, "Billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio unreachable");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning(ex, "Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri?.AbsolutePath);
                if (api is ResponseDeserializationException || status is 401 or 403 || status >= 500)
                    return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
                if (status == 429)
                    return new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Temporarily unavailable.", ex);
                if (status == 404)
                    return new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex);
                return new SubscriptionException(HttpStatusCode.Conflict, detail ?? "The billing provider refused the request.", ex);
            default:
                return new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out var m1); errors = m1?.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out var m2); errors = m2?.Errors; break;
            case ApiException<CancelSubscriptionError> e:
                if (e.Error.TryGetCancelSubscriptionErrorResponse(out var u) && u.TryGetErrorListResponseModel(out var m3)) errors = m3.Errors;
                break;
        }
        return errors is { Count: > 0 } ? string.Join("; ", errors) : null;
    }
}
