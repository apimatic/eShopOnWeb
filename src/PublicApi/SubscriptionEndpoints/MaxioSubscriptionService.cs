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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioSubscriptionService
{
    Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<(List<SubscriptionDto> Subscriptions, bool Truncated)> ListMineAsync(string identity, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string identity, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string identity, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string identity, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio Advanced Billing is the system of record. The only link between an eShopOnWeb user and Maxio is the
/// Maxio customer "reference" (= the caller's identity from the JWT); nothing is stored locally.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const int SubscriptionsPerPage = 200;
    private const int MaxSubscriptionPages = 25;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    /// <summary>Shared by every write (each non-GET call): the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    // A fixed set of locks picked by key hash: copies of the same write arriving at once take turns.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public Task<(List<SubscriptionPlanDto>, bool)> ListPlansAsync(CancellationToken ct) =>
        Guard("ListPlans", write: false, ct, async token =>
        {
            var (rows, truncated) = await WalkPlans(token, stopWhen: null);
            return (rows.Select(ToPlanDto).ToList(), truncated);
        });

    public Task<(List<SubscriptionDto>, bool)> ListMineAsync(string identity, CancellationToken ct) =>
        Guard("ListMine", write: false, ct, async token =>
        {
            var customerId = await FindCustomerId(identity, token);
            if (customerId is null)
                return (new List<SubscriptionDto>(), false);
            var (rows, truncated) = await WalkSubscriptions(customerId.Value, token, stopWhen: null);
            return (rows.Select(ToDto).ToList(), truncated);
        });

    // ---------------------------------------------------------------- writes

    public Task<SubscriptionDto> SubscribeAsync(string identity, string planHandle, CancellationToken ct) =>
        Guard("Subscribe", write: true, ct, token => Turn(identity, async () =>
        {
            var plan = await RequireOfferedPlan(planHandle, token);
            var customerId = await EnsureCustomer(identity, token);

            // Repeat: the caller already holds a live subscription to this plan -> that is the answer.
            var (existing, truncated) = await WalkSubscriptions(customerId, token,
                s => IsLive(s.State) && s.Product?.Id == plan.Id);
            var match = existing.FirstOrDefault(s => IsLive(s.State) && s.Product?.Id == plan.Id);
            if (match is not null)
            {
                _logger.LogWarning("Subscribe repeat matched existing subscription {SubscriptionId}", match.Id);
                return ToDto(match);
            }
            if (truncated)
                throw CannotDecide();

            var created = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductId = plan.Id,
                            CustomerId = customerId,
                            // No card is captured: the plans need no payment method, so the first charge is invoiced.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        }
                    }
                }, SendOnce, token);
            return ToDto(created.Subscription);
        }, token));

    public Task<SubscriptionDto> SwitchAsync(string identity, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard("Switch", write: true, ct, token => Turn("sub:" + subscriptionId, async () =>
        {
            var plan = await RequireOfferedPlan(planHandle, token);
            var own = await RequireOwnSubscription(identity, subscriptionId, token);

            if (IsLive(own.State) && own.Product?.Id == plan.Id)
            {
                _logger.LogWarning("Switch repeat: subscription {SubscriptionId} already on target plan", subscriptionId);
                return ToDto(own);
            }

            var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductId = plan.Id }
                    }
                }, SendOnce, token);
            return ToDto(migrated.Subscription);
        }, token));

    public Task<SubscriptionDto> CancelAsync(string identity, int subscriptionId, CancellationToken ct) =>
        Guard("Cancel", write: true, ct, token => Turn("sub:" + subscriptionId, async () =>
        {
            var own = await RequireOwnSubscription(identity, subscriptionId, token);
            if (own.State == SubscriptionState.Canceled)
            {
                _logger.LogWarning("Cancel repeat: subscription {SubscriptionId} already canceled", subscriptionId);
                return ToDto(own);
            }

            var canceled = await _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                SendOnce, token);
            return ToDto(canceled.Subscription);
        }, token));

    // ---------------------------------------------------------------- decision reads

    /// <summary>Invariant: a plan handle must be one of the plans the configured family offers.</summary>
    private async Task<Product> RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioBillingException(400, "planHandle is required.");
        var (rows, truncated) = await WalkPlans(ct, p => Matches(p, planHandle));
        var plan = rows.FirstOrDefault(p => Matches(p, planHandle));
        if (plan?.Id is null)
        {
            if (truncated) throw CannotDecide();
            throw new MaxioBillingException(400, $"'{planHandle}' is not an available subscription plan.");
        }
        return plan;

        static bool Matches(Product p, string handle) =>
            p.ArchivedAt is null && string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Invariant: a subscription id must belong to the caller's own Maxio customer.</summary>
    private async Task<Subscription> RequireOwnSubscription(string identity, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(identity, ct)
            ?? throw new MaxioBillingException(404, "Subscription not found.");
        var (rows, truncated) = await WalkSubscriptions(customerId, ct, s => s.Id == subscriptionId);
        var own = rows.FirstOrDefault(s => s.Id == subscriptionId);
        if (own is null)
        {
            if (truncated) throw CannotDecide();
            throw new MaxioBillingException(404, "Subscription not found.");
        }
        return own;
    }

    private static MaxioBillingException CannotDecide() =>
        new(502, "Could not verify the request against Maxio (too many results); nothing was changed.");

    // ---------------------------------------------------------------- customer

    private async Task<int?> FindCustomerId(string identity, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = identity },
                cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string identity, CancellationToken ct)
    {
        var id = await FindCustomerId(identity, ct);
        if (id is not null) return id.Value;

        var email = identity.Contains('@') ? identity : identity + "@eshop.invalid";
        var local = email[..email.IndexOf('@')];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "eShopOnWeb User",
                            Email = email,
                            Reference = identity,
                        }
                    }
                }, SendOnce, ct);
            return created.Customer.Id ?? throw new MaxioBillingException(502, "Maxio returned a customer without an id; outcome unknown.");
        }
        catch (Exception ex) when (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
        {
            // Another process may have created the customer between our read and write: the loser re-reads once.
            var winner = await FindCustomerId(identity, ct);
            if (winner is not null) return winner.Value;
            throw;
        }
    }

    // ---------------------------------------------------------------- paged walks

    private async Task<(List<Product> Rows, bool Truncated)> WalkPlans(CancellationToken ct, Func<Product, bool>? stopWhen)
    {
        var rows = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct);
            var items = batch.Select(b => b.Product).Where(p => p is not null).ToList();
            rows.AddRange(items);
            if (stopWhen is not null && items.Any(stopWhen)) return (rows, false);
            if (batch.Count < PlansPerPage) return (rows, false);
        }
        return (rows, true);
    }

    private async Task<(List<Subscription> Rows, bool Truncated)> WalkSubscriptions(int customerId, CancellationToken ct, Func<Subscription, bool>? stopWhen)
    {
        var rows = new List<Subscription>();
        var seen = new HashSet<int?>();
        for (var page = 1; page <= MaxSubscriptionPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = SubscriptionsPerPage,
                }, cancellationToken: ct);
            var items = batch.Select(b => b.Subscription).Where(s => s is not null).Cast<Subscription>().ToList();
            foreach (var item in items)
                if (seen.Add(item.Id)) rows.Add(item);
            if (stopWhen is not null && items.Any(stopWhen)) return (rows, false);
            if (batch.Count < SubscriptionsPerPage) return (rows, false);
        }
        return (rows, true);
    }

    // ---------------------------------------------------------------- mapping

    private static bool IsLive(SubscriptionState? state) =>
        state is not null
        && state != SubscriptionState.Canceled
        && state != SubscriptionState.Expired
        && state != SubscriptionState.FailedToCreate
        && state != SubscriptionState.TrialEnded;

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription? s)
    {
        if (s?.Id is null)
            throw new MaxioBillingException(502, "Maxio returned a subscription that could not be read; outcome unknown.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = s.ProductPriceInCents,
            Price = s.ProductPriceInCents / 100m,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt,
        };
    }

    // ---------------------------------------------------------------- plumbing

    private static async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// One home for the total call budget and for turning SDK failures into the caller's status.
    /// Reads are also cut by the caller hanging up; a write runs on the budget alone so a hang-up never
    /// abandons it after Maxio may have acted.
    /// </summary>
    private async Task<T> Guard<T>(string operation, bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> call)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        const string Unknown = " The outcome is unknown: check GET /api/my-subscriptions before retrying.";
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("Maxio {Operation} succeeded", operation);
            return result;
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning("Maxio {Operation} refused with {Status}: {Message}", operation, ex.StatusCode, ex.Message);
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, status);
            if (status is >= 400 and < 500 && status is not (401 or 403 or 429))
                throw new MaxioBillingException(status, "Maxio rejected the request.", ex);
            throw new MaxioBillingException(502, "Maxio returned a response that could not be processed." + (write ? Unknown : ""), ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Describe(ex);
            if (status is 401 or 403)
            {
                _logger.LogError("Maxio {Operation} rejected our credentials (HTTP {Status})", operation, status);
                throw new MaxioBillingException(502, "Billing provider unavailable.", ex);
            }
            if (status == 429)
            {
                _logger.LogError("Maxio {Operation} is rate limiting us", operation);
                throw new MaxioBillingException(503, "Billing provider is busy; try again shortly.", ex);
            }
            if (status is >= 400 and < 500)
            {
                _logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {Detail}", operation, status, detail);
                throw new MaxioBillingException(status, detail, ex);
            }
            _logger.LogError("Maxio {Operation} failed with HTTP {Status}: {Detail}", operation, status, detail);
            throw new MaxioBillingException(502, "Billing provider error." + (write ? Unknown : ""), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new MaxioBillingException(504, "Billing provider did not answer in time." + (write ? Unknown : ""), ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded the call budget", operation);
            throw new MaxioBillingException(504, "Billing provider did not answer in time." + (write ? Unknown : ""), ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed before an answer was received", operation);
            throw new MaxioBillingException(502, "Billing provider unreachable." + (write ? Unknown : ""), ex);
        }
    }

    /// <summary>Caller-safe description of a Maxio 4xx (no SDK type names, URLs or stack text).</summary>
    private static string Describe(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var list):
                return string.Join(" ", list.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var list):
                return string.Join(" ", list.Errors);
            case ApiException<RawError> e:
                var text = e.Error.ReadAsString();
                return string.IsNullOrWhiteSpace(text) ? $"Maxio rejected the request (HTTP {(int)ex.StatusCode})." : Truncate(text);
            default:
                return $"Maxio rejected the request (HTTP {(int)ex.StatusCode}).";
        }
    }

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
}
