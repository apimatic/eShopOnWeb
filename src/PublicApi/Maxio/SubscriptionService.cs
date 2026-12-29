using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio-backed subscriptions. Maxio is the system of record: nothing is stored locally. The Maxio customer is
/// linked to the eShopOnWeb user through the customer <c>reference</c> (the lower-cased user name from the JWT).
/// None of the Maxio writes has a real idempotency key, so each is settled by a read before the write and
/// again after any refusal or dropped call (see maxio-advanced-billing-plan.md, REPEATS).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PageSize = 200;
    private const int MaxCatalogPages = 50;

    // Writes are never resent by the SDK; the application owns reconciliation.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // Striped in-process locks: serialise one user's concurrent requests without keeping per-user state.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var flow = new Flow(ct);
        return await Guard(() => LoadPlansAsync(flow.Read));
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var flow = new Flow(ct);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerIdAsync(Reference(userName), flow.Read);
            if (customerId is null)
            {
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            }

            var subs = await ListSubscriptionsOfAsync(customerId.Value, flow.Read);
            return subs.Select(ToDto).ToList();
        });
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        planHandle = RequireHandle(planHandle);
        using var flow = new Flow(ct);
        var reference = Reference(userName);
        await using var _ = await AcquireAsync($"{reference}|plan|{planHandle}", flow.Write);

        return await Guard(async () =>
        {
            await RequireOfferedPlanAsync(planHandle, flow.Read);

            var customerId = await EnsureCustomerAsync(userName, reference, flow);

            var existing = await FindLiveByPlanAsync(customerId, planHandle, flow.Read);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe: user already holds plan {Plan} as subscription {Id}", planHandle, existing.Id);
                return ToDto(await ReadAsync(existing.Id!.Value, flow.Read));
            }

            try
            {
                var created = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no payment method: bill by invoice (remittance) instead of capturing a card.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    },
                    NoRetry,
                    flow.Write);

                var id = created.Subscription?.Id
                    ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                _logger.LogInformation("Subscribe: created subscription {Id} on plan {Plan}", id, planHandle);
                return ToDto(await ReadAsync(id, flow.Read));
            }
            catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
            {
                // Settle by reading what the user holds now: a live subscription on this plan is the success.
                _logger.LogWarning("Subscribe: write refused or outcome unknown ({Type}); reconciling", ex.GetType().Name);
                var held = await FindLiveByPlanAsync(customerId, planHandle, flow.Read);
                if (held is not null)
                {
                    return ToDto(await ReadAsync(held.Id!.Value, flow.Read));
                }

                throw;
            }
        });
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        planHandle = RequireHandle(planHandle);
        using var flow = new Flow(ct);
        var reference = Reference(userName);
        await using var _ = await AcquireAsync($"{reference}|sub|{subscriptionId}", flow.Write);

        return await Guard(async () =>
        {
            await RequireOfferedPlanAsync(planHandle, flow.Read);
            var customerId = await FindCustomerIdAsync(reference, flow.Read);
            var current = await RequireOwnedAsync(customerId, subscriptionId, flow.Read);

            if (IsOnPlan(current, planHandle))
            {
                return ToDto(current);
            }

            if (!IsLive(current) || !(current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing))
            {
                throw new SubscriptionException(409, "Only an active or trialing subscription can be moved to another plan.");
            }

            try
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    },
                    NoRetry,
                    flow.Write);
            }
            catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
            {
                _logger.LogWarning("Switch: write refused or outcome unknown ({Type}); reconciling", ex.GetType().Name);
                var after = await ReadAsync(subscriptionId, flow.Read);
                if (IsOnPlan(after, planHandle))
                {
                    return ToDto(after);
                }

                throw;
            }

            var confirmed = await ReadAsync(subscriptionId, flow.Read);
            _logger.LogInformation("Switch: subscription {Id} moved to plan {Plan}", subscriptionId, planHandle);
            return ToDto(confirmed);
        });
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var flow = new Flow(ct);
        var reference = Reference(userName);
        await using var _ = await AcquireAsync($"{reference}|sub|{subscriptionId}", flow.Write);

        return await Guard(async () =>
        {
            var customerId = await FindCustomerIdAsync(reference, flow.Read);
            var current = await RequireOwnedAsync(customerId, subscriptionId, flow.Read);

            if (current.State == SubscriptionState.Canceled)
            {
                return ToDto(current);
            }

            try
            {
                await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    NoRetry,
                    flow.Write);
            }
            catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
            {
                _logger.LogWarning("Cancel: write refused or outcome unknown ({Type}); reconciling", ex.GetType().Name);
                var after = await ReadAsync(subscriptionId, flow.Read);
                if (after.State == SubscriptionState.Canceled)
                {
                    return ToDto(after);
                }

                throw;
            }

            var confirmed = await ReadAsync(subscriptionId, flow.Read);
            _logger.LogInformation("Cancel: subscription {Id} is now {State}", subscriptionId, confirmed.State?.Value);
            return ToDto(confirmed);
        });
    }

    // ---------------------------------------------------------------- Maxio reads / helpers

    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxCatalogPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = page, PerPage = PageSize },
                cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null)
                {
                    continue;
                }

                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PageSize)
            {
                return new PlanList(plans, true);
            }
        }

        return new PlanList(plans, false);
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var catalog = await LoadPlansAsync(ct);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
        {
            return;
        }

        if (!catalog.IsComplete)
        {
            throw new SubscriptionException(503, "The plan catalog could not be read completely; try again later.");
        }

        throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, Flow flow)
    {
        var existing = await FindCustomerIdAsync(reference, flow.Read);
        if (existing is not null)
        {
            return existing.Value;
        }

        var user = await _userManager.FindByNameAsync(userName)
            ?? throw new SubscriptionException(401, "Unknown user.");
        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionException(422, "The user has no email address; a billing customer cannot be created.");
        }

        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "(eShopOnWeb)",
                            Email = email,
                            Reference = reference,
                        },
                    },
                },
                NoRetry,
                flow.Write);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");
        }
        catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
        {
            _logger.LogWarning("CreateCustomer refused or outcome unknown ({Type}); reconciling by reference", ex.GetType().Name);
            var again = await FindCustomerIdAsync(reference, flow.Read);
            if (again is not null)
            {
                return again.Value;
            }

            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsOfAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(s => s.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveByPlanAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await ListSubscriptionsOfAsync(customerId, ct);
        return subs.FirstOrDefault(s => IsLive(s) && IsOnPlan(s, planHandle));
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return response.Subscription
            ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
    }

    /// <summary>The subscription must be one of the caller's own; otherwise it is reported as not found.</summary>
    private async Task<Subscription> RequireOwnedAsync(int? customerId, int subscriptionId, CancellationToken ct)
    {
        if (customerId is not null)
        {
            var subs = await ListSubscriptionsOfAsync(customerId.Value, ct);
            var found = subs.FirstOrDefault(s => s.Id == subscriptionId);
            if (found is not null)
            {
                // ListCustomerSubscriptions may not carry every field; the read is the authoritative state.
                return await ReadAsync(subscriptionId, ct);
            }

            // Mitigation for an unverified server-side cap on the list: confirm ownership on the record itself.
            try
            {
                var direct = await ReadAsync(subscriptionId, ct);
                if (direct.Customer?.Id == customerId)
                {
                    return direct;
                }
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
            }
        }

        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static bool IsOnPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.Product?.Handle,
            s.Product?.Name,
            cents,
            cents / 100m,
            s.State?.Value,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CancelAtEndOfPeriod ?? false);
    }

    private static string Reference(string userName) => userName.Trim().ToLowerInvariant();

    private static string RequireHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new SubscriptionException(400, "A plan handle is required.");
        }

        return handle.Trim();
    }

    // ---------------------------------------------------------------- locking and deadlines

    private static async Task<LockLease> AcquireAsync(string key, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        try
        {
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw new SubscriptionException(503, "The request timed out waiting for a concurrent request of the same user.");
        }

        return new LockLease(gate);
    }

    private sealed class LockLease : IAsyncDisposable
    {
        private SemaphoreSlim? _gate;
        public LockLease(SemaphoreSlim gate) => _gate = gate;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// One call budget per request. Reads also stop when the caller hangs up; writes run on the budget alone, so
    /// a hang-up never cuts a write the provider may already be carrying out.
    /// </summary>
    private sealed class Flow : IDisposable
    {
        private readonly CancellationTokenSource _budget = new(Budget);
        private readonly CancellationTokenSource _read;

        public Flow(CancellationToken requestAborted)
        {
            _read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _budget.Token);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _budget.Token;

        public void Dispose()
        {
            _read.Dispose();
            _budget.Dispose();
        }
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>A Maxio refusal or a dropped call: the write may or may not have taken effect.</summary>
    private static bool IsRefusalOrUnknownOutcome(Exception ex) =>
        ex is ApiException or SdkConnectionException or OperationCanceledException;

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
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (status {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            LogApiFailure(ex);
            var detail = Detail(ex);
            if (status == 422)
            {
                throw new SubscriptionException(422, detail ?? "The billing provider rejected the request.", ex);
            }

            // 401/403/429 and everything else are our problem (credentials, quota, config), not the caller's.
            throw new SubscriptionException(status == 429 ? 503 : 502, "The billing provider is unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time; the outcome could not be confirmed.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing provider is unreachable; the outcome could not be confirmed.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "The request exceeded its time budget; the outcome could not be confirmed.", ex);
        }
    }

    private void LogApiFailure(ApiException ex)
    {
        // Correlation: status + the response's request-id style headers; never the key.
        var ids = string.Join(",", ex.Headers
            .Where(h => h.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase) && h.Key.Contains("request", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key}={string.Join('|', h.Value)}"));
        _logger.LogWarning("Maxio {Method} {Uri} answered {Status} {Ids}", ex.Method, ex.RequestUri?.AbsolutePath, (int)ex.StatusCode, ids);
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e => e.Error.Match(
            onErrorListResponseModel: m => string.Join("; ", m.Errors),
            otherwise: _ => null),
        ApiException<MigrateSubscriptionProductError> e => e.Error.Match(
            onErrorListResponseModel: m => string.Join("; ", m.Errors),
            otherwise: _ => null),
        _ => null,
    };
}
