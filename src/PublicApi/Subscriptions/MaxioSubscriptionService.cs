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
/// Maxio Advanced Billing backed subscription service. Maxio is the system of record: nothing is stored locally.
/// Idempotency is by read-before-write reconciliation (customer by reference, subscription by plan handle among the
/// customer's live subscriptions, switch/cancel by the record already being in the target state).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 20;
    private const string FallbackLastName = "Shopper";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    // Writes go out exactly once; the SDK would otherwise resend on 408/425/429/503 (any verb) and DELETE on 5xx.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    // Fixed set of locks picked by hash: serialises repeats of the same user/subscription within this process.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct) =>
        Run(ct, linkCaller: true, token => LoadPlansAsync(token));

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(ct, linkCaller: true, async token =>
        {
            var customerId = await FindCustomerIdAsync(userName, token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(customerId.Value, token);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run(ct, linkCaller: false, token => Serialised(userName, async () =>
        {
            await RequireOfferedPlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(userName, token);

            // Repeat: the customer already holds a live subscription to this plan.
            var existing = FindLive(await ListCustomerSubscriptionsAsync(customerId, token), planHandle);
            if (existing is not null) return ToDto(existing);

            var created = await Write(
                async () => (await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // The app captures no card; bill by invoice (remittance) so no payment profile is required.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, SendOnce, token)).Subscription,
                async () => FindLive(await ListCustomerSubscriptionsAsync(customerId, token), planHandle));

            return await ConfirmAsync(created, token);
        }, token));

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Run(ct, linkCaller: false, token => Serialised("sub:" + subscriptionId, async () =>
        {
            await RequireOfferedPlanAsync(newPlanHandle, token);
            var owned = await RequireOwnedAsync(userName, subscriptionId, token);

            // Repeat: already on the requested plan.
            if (IsLive(owned) && owned.Product?.Handle == newPlanHandle) return ToDto(owned);
            if (!IsLive(owned)) throw new SubscriptionException(422, "The subscription is not active and cannot be switched.");

            var migrated = await Write(
                async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = newPlanHandle,
                                PreservePeriod = true // prorate and keep the existing billing date
                            }
                        }
                    }, SendOnce, token)).Subscription,
                async () =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token)).Subscription;
                    return s is not null && IsLive(s) && s.Product?.Handle == newPlanHandle ? s : null;
                });

            return await ConfirmAsync(migrated, token);
        }, token));

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(ct, linkCaller: false, token => Serialised("sub:" + subscriptionId, async () =>
        {
            var owned = await RequireOwnedAsync(userName, subscriptionId, token);

            // Repeat: already canceled/ended.
            if (!IsLive(owned)) return ToDto(owned);

            var canceled = await Write(
                async () => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, token)).Subscription,
                async () =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: token)).Subscription;
                    return s is not null && !IsLive(s) ? s : null;
                });

            return await ConfirmAsync(canceled, token);
        }, token));

    // ---- plans -----------------------------------------------------------------------------------------------

    private async Task<SubscriptionPlanList> LoadPlansAsync(CancellationToken ct)
    {
        var result = new SubscriptionPlanList();
        var familyId = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = page, PerPage = PlansPerPage },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionException(502, "The configured subscription product family was not found.", ex);
            }

            foreach (var p in items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)))
            {
                result.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (items.Count < PlansPerPage) return result;
        }
        result.IsComplete = false;
        return result;
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var plans = await LoadPlansAsync(ct);
        if (plans.Plans.Any(p => p.Handle == handle)) return;
        if (!plans.IsComplete) throw new SubscriptionException(503, "The plan list is incomplete; try again later.");
        throw new SubscriptionException(422, $"Unknown subscription plan '{handle}'.");
    }

    // ---- customer --------------------------------------------------------------------------------------------

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var id = await FindCustomerIdAsync(userName, ct);
        if (id is not null) return id.Value;

        if (!userName.Contains('@'))
            throw new SubscriptionException(422, "The signed-in user has no email address to bill.");
        var local = userName[..userName.IndexOf('@')];

        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Customer" : local,
                            LastName = FallbackLastName,
                            Email = userName,
                            Reference = userName
                        }
                    }
                }, SendOnce, ct);
            if (created.Customer?.Id is { } newId) return newId;
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException<CreateCustomerError>)
        {
            // Dropped call, or a refusal such as "reference already taken" from a concurrent request on another
            // instance: read once more; a match is the success, otherwise the original error stands.
            var again = await FindCustomerIdAsync(userName, ct);
            if (again is not null) return again.Value;
            throw;
        }
        throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");
    }

    // ---- subscriptions ---------------------------------------------------------------------------------------

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(l => l.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userName, ct);
        if (customerId is not null)
        {
            var owned = (await ListCustomerSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null) return owned;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsLive(Subscription s)
    {
        var state = s.State?.Value;
        return state is not null && state != SubscriptionState.Canceled.Value
            && state != SubscriptionState.Expired.Value && state != SubscriptionState.FailedToCreate.Value;
    }

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);

    /// <summary>Re-reads the subscription so the answer reflects Maxio's state (plan, price, state, next billing date).</summary>
    private async Task<SubscriptionDto> ConfirmAsync(Subscription written, CancellationToken ct)
    {
        if (written.Id is not { } id) return ToDto(written);
        try
        {
            var read = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            return ToDto(read ?? written);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _logger.LogWarning(ex, "Confirmation read of subscription {SubscriptionId} failed; returning write response.", id);
            return ToDto(written);
        }
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    // ---- plumbing --------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends a write once. If the connection drops or times out the outcome is unknown: reconcile by reading;
    /// a match is the success, otherwise report that the outcome is unknown. A provider answer always stands.
    /// </summary>
    private async Task<Subscription> Write(Func<Task<Subscription?>> write, Func<Task<Subscription?>> reconcile)
    {
        try
        {
            return await write() ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
        }
        catch (SdkConnectionException ex)
        {
            Subscription? found = null;
            try { found = await reconcile(); } catch (Exception rex) when (rex is SdkException) { }
            if (found is not null) return found;
            throw new SubscriptionException(502, "The billing provider did not answer; the outcome is unknown. Check your subscriptions before retrying.", ex);
        }
    }

    private static async Task<T> Serialised<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    private async Task<T> Run<T>(CancellationToken caller, bool linkCaller, Func<CancellationToken, Task<T>> body)
    {
        // Total call budget. Writes run on the budget alone so a hang-up never cuts one after the provider may have acted.
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider took too long to answer.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing provider took too long to answer.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing provider is unreachable.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(500, "Billing is not configured correctly.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", status);
            return new SubscriptionException(502, status is >= 200 and < 300
                ? "The billing provider's answer could not be read; the outcome is unknown."
                : "The billing provider rejected the request.", ex);
        }

        var detail = ErrorDetail(ex);
        _logger.LogWarning("Maxio refused request: HTTP {Status} {Detail}", status, detail);
        return status switch
        {
            404 => new SubscriptionException(404, "Not found.", ex),
            409 or 422 => new SubscriptionException(422, detail ?? "The billing provider refused the request.", ex),
            429 => new SubscriptionException(429, "Billing is rate limited; try again shortly.", ex),
            _ => new SubscriptionException(502, "The billing provider is unavailable.", ex)
        };
    }

    private static string? ErrorDetail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return m.Errors.FirstOrDefault();
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return m.Errors.FirstOrDefault();
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var c):
                string? msg = null;
                if (c.TryGetErrorListResponseModel(out var l)) msg = l.Errors.FirstOrDefault();
                else if (c.TryGetSingleErrorResponseModel(out var s)) msg = s.Error;
                return msg;
            case ApiException<CreateCustomerError>:
                return "The billing provider rejected the customer details.";
            default:
                return null;
        }
    }
}
