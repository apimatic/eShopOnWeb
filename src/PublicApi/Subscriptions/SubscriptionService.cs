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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts the Maxio SDK. Maxio is the system of record: nothing about customers or subscriptions is stored locally.
/// Every write goes out once (retries off) and is settled by a read when its outcome is ambiguous.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    // Writes are never resent by the SDK.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int PlanPageSize = 200;   // documented maximum
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Fixed-size striped gate: serialises one user's settle-read/write/read-back inside this process.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyHandle;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _familyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanCatalogResult> GetPlansAsync(CancellationToken ct) =>
        Run(ct, c => LoadPlansAsync(c));

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(SubscriptionCaller caller, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(ct, async c =>
        {
            var customerId = await FindCustomerIdAsync(caller, c);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, c);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(SubscriptionCaller caller, string planHandle, CancellationToken ct) =>
        Run(ct, async c =>
        {
            await RequireOfferedPlanAsync(planHandle, c);
            using var gate = await EnterGateAsync(caller.UserId, c);

            var customerId = await EnsureCustomerAsync(caller, c);
            var held = FindLive(await ListSubscriptionsAsync(customerId, c), planHandle);
            if (held is not null)
            {
                _logger.LogInformation("Subscribe settled by read: user {UserId} already holds {Plan} (subscription {Id})", caller.UserId, planHandle, held.Id);
                return ToDto(held);
            }

            Subscription? created = null;
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription { ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no card: collect by invoice/remittance rather than automatic charge.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, SendOnce, c);
                created = response.Subscription;
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var detail = ex.Error.TryGetErrorListResponseModel(out var list) ? string.Join("; ", list.Errors) : null;
                var failure = Translate(ex, detail);
                var settled = await SettleSubscribeAsync(customerId, planHandle, c);
                if (settled is null) throw failure;
                created = settled;
            }
            catch (Exception ex) when (ex is SdkException or OperationCanceledException)
            {
                var failure = Translate(ex, null);
                var settled = await SettleSubscribeAsync(customerId, planHandle, c);
                if (settled is null) throw failure;
                created = settled;
            }

            // Detect a duplicate created by a concurrent request on another instance.
            var all = await ListSubscriptionsAsync(customerId, c);
            var dupes = all.Where(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)).OrderBy(s => s.Id).ToList();
            if (dupes.Count > 1)
            {
                _logger.LogError("Duplicate live subscriptions on {Plan} for user {UserId}: {Ids}", planHandle, caller.UserId, string.Join(",", dupes.Select(d => d.Id)));
                created = dupes[0];
            }

            var subscription = created ?? dupes.FirstOrDefault()
                ?? throw new SubscriptionException(502, "The billing provider returned no subscription.", true);
            var read = await ReadBackAsync(subscription, c);
            if (!Equals(read.State, SubscriptionState.Active))
            {
                _logger.LogWarning("Subscription {Id} for user {UserId} created in state {State}, not active", read.Id, caller.UserId, read.State?.Value);
            }
            _logger.LogInformation("Subscribed user {UserId} to {Plan}: subscription {Id} state {State}", caller.UserId, planHandle, read.Id, read.State?.Value);
            return ToDto(read);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(SubscriptionCaller caller, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Run(ct, async c =>
        {
            await RequireOfferedPlanAsync(newPlanHandle, c);
            using var gate = await EnterGateAsync(caller.UserId, c);

            var (customerId, owned) = await FindOwnedAsync(caller, subscriptionId, c);
            if (string.Equals(owned.Product?.Handle, newPlanHandle, StringComparison.Ordinal))
            {
                _logger.LogInformation("Switch settled by read: subscription {Id} already on {Plan}", subscriptionId, newPlanHandle);
                return ToDto(owned);
            }
            if (!IsLive(owned))
                throw new SubscriptionException(409, "This subscription is not active and cannot be switched.");

            try
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle }
                        }
                    }, SendOnce, c);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                var detail = ex.Error.TryGetErrorListResponseModel(out var list) ? string.Join("; ", list.Errors) : null;
                await SettleOrThrowAsync(customerId, subscriptionId, s => Handle(s) == newPlanHandle, Translate(ex, detail), c);
            }
            catch (Exception ex) when (ex is SdkException or OperationCanceledException)
            {
                await SettleOrThrowAsync(customerId, subscriptionId, s => Handle(s) == newPlanHandle, Translate(ex, null), c);
            }

            var read = await ReadSubscriptionAsync(subscriptionId, c);
            _logger.LogInformation("Switched subscription {Id} of user {UserId} to {Plan}", subscriptionId, caller.UserId, newPlanHandle);
            return ToDto(read);
        });

    public Task<SubscriptionDto> CancelAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct) =>
        Run(ct, async c =>
        {
            using var gate = await EnterGateAsync(caller.UserId, c);

            var (customerId, owned) = await FindOwnedAsync(caller, subscriptionId, c);
            if (Equals(owned.State, SubscriptionState.Canceled))
            {
                _logger.LogInformation("Cancel settled by read: subscription {Id} already canceled", subscriptionId);
                return ToDto(owned);
            }

            try
            {
                await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, c);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                string? detail = null;
                if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var body) && body.TryGetErrorListResponseModel(out var list))
                    detail = string.Join("; ", list.Errors);
                await SettleOrThrowAsync(customerId, subscriptionId, s => Equals(s.State, SubscriptionState.Canceled), Translate(ex, detail), c);
            }
            catch (Exception ex) when (ex is SdkException or OperationCanceledException)
            {
                await SettleOrThrowAsync(customerId, subscriptionId, s => Equals(s.State, SubscriptionState.Canceled), Translate(ex, null), c);
            }

            var read = await ReadSubscriptionAsync(subscriptionId, c);
            _logger.LogInformation("Canceled subscription {Id} of user {UserId}, state {State}", subscriptionId, caller.UserId, read.State?.Value);
            return ToDto(read);
        });

    // ---------------------------------------------------------------- bounded execution + translation

    /// <summary>One total budget for the whole handler. Writes pass CancellationToken.None so a hang-up never cuts them.</summary>
    private async Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(503, "The billing provider did not answer in time.", true, ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // Reads (and anything not handled at a write site) land here.
            throw Translate(ex, null);
        }
    }

    private SubscriptionException Translate(Exception ex, string? detail)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio returned an unreadable success body ({Target})", rde.TargetType);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", true, ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio answered {Status} for {Method} {Path}: {Detail}", status, api.Method, api.RequestUri?.AbsolutePath, detail ?? BodySnippet(api));
                if (status is 401 or 403) return new SubscriptionException(502, "The billing provider is unavailable.", false, ex);
                if (status == 429) return new SubscriptionException(503, "The billing provider is temporarily unavailable.", false, ex);
                if (status == 404) return new SubscriptionException(404, "Not found.", false, ex);
                if (status is >= 400 and < 500)
                    return new SubscriptionException(status == 400 ? 400 : (status == 409 ? 409 : 422), detail ?? "The billing provider rejected the request.", false, ex);
                return new SubscriptionException(502, "The billing provider failed to process the request.", false, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(503, "The billing provider did not answer in time.", true, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio call failed to connect");
                return new SubscriptionException(503, "The billing provider is unreachable.", true, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or not applicable");
                return new SubscriptionException(502, "The billing provider is unavailable.", false, ex);
            case OperationCanceledException:
                return new SubscriptionException(503, "The billing provider did not answer in time.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new SubscriptionException(502, "The billing provider failed to process the request.", false, ex);
        }
    }

    private static string? BodySnippet(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            var text = raw.Error.ReadAsString();
            return text.Length > 300 ? text[..300] : text;
        }
        return null;
    }

    private static async Task<IDisposable> EnterGateAsync(string userId, CancellationToken ct)
    {
        var gate = Gates[(uint)userId.GetHashCode() % (uint)Gates.Length];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    // ---------------------------------------------------------------- plans

    private async Task<PlanCatalogResult> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PlanPageSize
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product))
            {
                if (p is null || string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents is null ? null : p.PriceInCents / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (items.Count < PlanPageSize) { complete = true; break; }
        }
        if (!complete) _logger.LogWarning("Plan list for family {Family} was cut short at {Pages} pages", _familyHandle, MaxPlanPages);
        return new PlanCatalogResult(plans, complete);
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var catalog = await LoadPlansAsync(ct);
        if (catalog.Plans.Any(p => p.Handle == planHandle)) return;
        if (!catalog.IsComplete)
            throw new SubscriptionException(503, "The plan list could not be fully loaded; try again.", true);
        throw new SubscriptionException(400, $"'{planHandle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- customers

    private async Task<int?> FindCustomerIdAsync(SubscriptionCaller caller, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = caller.UserId }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(SubscriptionCaller caller, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(caller, ct);
        if (existing is not null) return existing.Value;

        var email = !string.IsNullOrWhiteSpace(caller.Email) ? caller.Email! : $"{caller.UserName}@users.invalid";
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
                            FirstName = string.IsNullOrWhiteSpace(local) ? caller.UserName : local,
                            LastName = "Customer",
                            Email = email,
                            Reference = caller.UserId
                        }
                    }
                }, SendOnce, ct);
            var id = created.Customer.Id ?? throw new SubscriptionException(502, "The billing provider returned no customer id.", true);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}", id, caller.UserId);
            return id;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            var failure = Translate(ex, null);
            // Dropped call or "reference already taken": settle by reading what Maxio holds.
            var settled = await FindCustomerIdAsync(caller, ct);
            if (settled is not null)
            {
                _logger.LogWarning("Customer create for user {UserId} settled by read after {Status}", caller.UserId, failure.StatusCode);
                return settled.Value;
            }
            throw failure;
        }
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<(int CustomerId, Subscription Subscription)> FindOwnedAsync(SubscriptionCaller caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(caller, ct) ?? throw new SubscriptionException(404, "Subscription not found.");
        var owned = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId)
            ?? throw new SubscriptionException(404, "Subscription not found.");
        return (customerId, owned);
    }

    private async Task<Subscription?> SettleSubscribeAsync(int customerId, string planHandle, CancellationToken ct) =>
        FindLive(await ListSubscriptionsAsync(customerId, ct), planHandle);

    private async Task SettleOrThrowAsync(int customerId, int subscriptionId, Func<Subscription, bool> done, SubscriptionException failure, CancellationToken ct)
    {
        var current = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        if (current is not null && done(current))
        {
            _logger.LogWarning("Write on subscription {Id} settled by read after {Status}", subscriptionId, failure.StatusCode);
            return;
        }
        throw failure;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return response.Subscription ?? throw new SubscriptionException(502, "The billing provider returned no subscription.");
    }

    private async Task<Subscription> ReadBackAsync(Subscription s, CancellationToken ct) =>
        s.Id is int id ? await ReadSubscriptionAsync(id, ct) : s;

    private static string? Handle(Subscription s) => s.Product?.Handle;

    private static bool IsLive(Subscription s) =>
        !(Equals(s.State, SubscriptionState.Canceled) || Equals(s.State, SubscriptionState.Expired) || Equals(s.State, SubscriptionState.FailedToCreate));

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.Where(s => IsLive(s) && string.Equals(Handle(s), planHandle, StringComparison.Ordinal)).OrderBy(s => s.Id).FirstOrDefault();

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents is null ? null : cents / 100m,
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
    }
}
