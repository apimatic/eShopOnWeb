using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single place that talks to Maxio Advanced Billing. Maxio is the only state: the Maxio customer's
/// reference is the eShopOnWeb user name, so every lookup is keyed on it.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;
    private const int MaxSubscriptions = 200;
    // Budget for one whole request handler (all SDK calls in it share one deadline).
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly string[] DeadStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    // ---------- public operations ----------

    public Task<PlanListResult> ListPlansAsync(CancellationToken requestAborted) =>
        Guard(requestAborted, async () =>
        {
            using var cts = ReadBudget(requestAborted);
            var (products, truncated) = await FetchPlansAsync(cts.Token);
            return new PlanListResult { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
        });

    public Task<SubscriptionDto> SubscribeAsync(string user, string planHandle, CancellationToken requestAborted) =>
        Guard(requestAborted, async () =>
        {
            using var readCts = ReadBudget(requestAborted);
            await EnsureOfferedPlanAsync(planHandle, readCts.Token);

            // writes run on the budget alone: a hang-up must not cut a write the provider is already carrying out
            using var cts = new CancellationTokenSource(CallBudget);
            var ct = cts.Token;

            var customer = await _converge.Once("customer:" + user,
                async c => await FindCustomerAsync(user, c),
                async c => (await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstNameFor(user),
                            LastName = "eShopOnWeb",
                            Email = user,
                            Reference = user,
                        },
                    },
                }, NoRetry, c)).Customer ?? throw new MaxioServiceException(502, "Billing provider returned an unusable response."),
                ct);

            var customerId = customer.Id ?? throw new MaxioServiceException(502, "Billing provider returned an unusable response.");

            var sub = await _converge.Once("sub:" + user + ":" + planHandle,
                async c => await FindLiveSubscriptionAsync(customerId, planHandle, c),
                async c => (await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = user + "|" + planHandle,
                            // no card capture: bill by invoice (remittance) so a payment method is not needed
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                        },
                    },
                }, NoRetry, c)).Subscription ?? throw new MaxioServiceException(502, "Billing provider returned an unusable response."),
                ct);

            return ToDto(sub);
        });

    public Task<SubscriptionListResult> ListMineAsync(string user, CancellationToken requestAborted) =>
        Guard(requestAborted, async () =>
        {
            using var cts = ReadBudget(requestAborted);
            var customer = await FindCustomerAsync(user, cts.Token);
            if (customer?.Id is not int customerId)
                return new SubscriptionListResult();

            var list = await ListSubscriptionsAsync(customerId, cts.Token);
            return new SubscriptionListResult
            {
                Subscriptions = list.Select(ToDto).ToList(),
                Truncated = list.Count >= MaxSubscriptions,
            };
        });

    public Task<SubscriptionDto> SwitchAsync(string user, int subscriptionId, string planHandle, CancellationToken requestAborted) =>
        Guard(requestAborted, async () =>
        {
            using var readCts = ReadBudget(requestAborted);
            await EnsureOfferedPlanAsync(planHandle, readCts.Token);
            var current = await ReadOwnedAsync(user, subscriptionId, readCts.Token);
            if (Same(current.Product?.Handle, planHandle)) return ToDto(current);
            if (IsDead(current))
                throw new MaxioServiceException(409, "The subscription is not active and cannot be switched.");

            using var cts = new CancellationTokenSource(CallBudget);
            var result = await _converge.Once("switch:" + subscriptionId,
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return Same(s?.Product?.Handle, planHandle) ? s : null;
                },
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, NoRetry, c)).Subscription ?? throw new MaxioServiceException(502, "Billing provider returned an unusable response."),
                cts.Token);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(string user, int subscriptionId, CancellationToken requestAborted) =>
        Guard(requestAborted, async () =>
        {
            using var readCts = ReadBudget(requestAborted);
            var current = await ReadOwnedAsync(user, subscriptionId, readCts.Token);
            if (IsDead(current)) return ToDto(current);

            using var cts = new CancellationTokenSource(CallBudget);
            var result = await _converge.Once("cancel:" + subscriptionId,
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && IsDead(s) ? s : null;
                },
                async c => (await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    NoRetry, c)).Subscription ?? throw new MaxioServiceException(502, "Billing provider returned an unusable response."),
                cts.Token);
            return ToDto(result);
        });

    // ---------- reads ----------

    private static CancellationTokenSource ReadBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private async Task<(List<Product> Products, bool Truncated)> FetchPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    // Invariant I1: the handle must be one of the plans this application offers (the family's full list).
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioServiceException(400, "A plan handle is required.");
        var (products, truncated) = await FetchPlansAsync(ct);
        if (products.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (truncated) throw new MaxioServiceException(503, "The plan list could not be read completely; try again later.");
        throw new MaxioServiceException(400, "Unknown plan handle.");
    }

    private async Task<Customer?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user },
                cancellationToken: ct);
            var c = response.Customer;
            return c is not null && string.Equals(c.Reference, user, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return items.Select(i => i.Subscription).Where(s => s is not null).ToList()!;
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct))
            .FirstOrDefault(s => Same(s.Product?.Handle, planHandle) && !IsDead(s));

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // Invariant I2: the subscription must belong to the authenticated user. Foreign or unknown => 404.
    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (s?.Customer is null || !string.Equals(s.Customer.Reference, user, StringComparison.Ordinal))
            throw new MaxioServiceException(404, "Subscription not found.");
        return s;
    }

    // ---------- mapping ----------

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    private static bool IsDead(Subscription s)
    {
        var state = s.State?.Value;
        return state is not null && DeadStates.Contains(state);
    }

    private static string FirstNameFor(string user)
    {
        var at = user.IndexOf('@');
        var local = at > 0 ? user[..at] : user;
        return string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents,
        Price = s.Product?.PriceInCents is long c ? c / 100m : null,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------- error boundary: one ladder, caller-safe messages ----------

    // A 422 from Maxio carries validation messages the caller can act on; log them and pass them on.
    private MaxioServiceException Rejected(HttpStatusCode status, ApiException ex, IReadOnlyList<string>? errors)
    {
        var detail = errors is { Count: > 0 } ? string.Join("; ", errors) : "The billing provider rejected the request.";
        _logger.LogWarning(ex, "Maxio rejected a write with HTTP {Status}: {Detail}", (int)status, detail);
        var code = (int)status is 404 or 409 or 422 ? (int)status : ((int)status is >= 400 and < 500 ? 400 : 502);
        return new MaxioServiceException(code, detail, ex);
    }

    private async Task<T> Guard<T>(CancellationToken requestAborted, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (MaxioServiceException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new MaxioServiceException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            throw Rejected(ex.StatusCode, ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
        {
            throw Rejected(ex.StatusCode, ex, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio rejected a call with HTTP {Status}", status);
            if (status is 401 or 403) throw new MaxioServiceException(502, "Billing provider unavailable.", ex);
            if (status == 429) throw new MaxioServiceException(503, "Billing provider is temporarily unavailable.", ex);
            if (status is 404 or 409 or 422)
                throw new MaxioServiceException(status, "The billing provider rejected the request.", ex);
            if (status is >= 400 and < 500) throw new MaxioServiceException(400, "The billing provider rejected the request.", ex);
            throw new MaxioServiceException(502, "Billing provider error.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio did not answer in time");
            throw new MaxioServiceException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new MaxioServiceException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new MaxioServiceException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio call exceeded the {Budget} budget", CallBudget);
            throw new MaxioServiceException(504, "The billing provider did not answer in time.", ex);
        }
    }
}
