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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing adapter. Every write follows one order: read what the user holds -> write ->
/// (after a refusal / dropped call) read again. Same-process repeats are serialised by a fixed striped lock
/// array keyed by the customer reference; nothing per user is retained.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // Total budget for one public operation (covers every SDK call in it, retries included).
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private const int PlanPageSize = 200;
    private const int PlanPageCap = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioSubscriptionBillingService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public API

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        Run(ct => LoadPlansAsync(ct), cancellationToken, write: false);

    public Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<UserSubscription>>(async ct =>
        {
            var existing = await FindCustomerIdAsync(customer.Reference, ct);
            if (existing is null)
            {
                return Array.Empty<UserSubscription>();
            }

            var plans = await LoadPlansAsync(ct);
            var handles = plans.Select(p => p.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var subs = await ListCustomerSubscriptionsAsync(existing.Value, ct);
            return subs
                .Where(s => s.Product?.Handle is { } h && handles.Contains(h))
                .Select(Map)
                .ToList();
        }, cancellationToken, write: false);

    public Task<UserSubscription> SubscribeAsync(BillingCustomer customer, string? planHandle, CancellationToken cancellationToken) =>
        Run(async ct =>
        {
            var plans = await LoadPlansAsync(ct);
            var handle = ResolvePlan(plans, planHandle);

            using var _ = await LockAsync(customer.Reference, ct);
            var customerId = await EnsureCustomerAsync(customer, ct);

            var held = await Settle(
                async () => (await ListCustomerSubscriptionsAsync(customerId, ct))
                    .FirstOrDefault(s => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) && IsLive(s)),
                async () =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // No card is captured in this flow: collect by invoice (remittance) so signup and
                                // plan changes never need a payment profile.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, cancellationToken: ct);
                    return response.Subscription;
                }, "subscribe", ct);

            _logger.LogInformation("Subscription {SubscriptionId} held by {Reference} on plan {Plan} state {State}",
                held.Id, customer.Reference, handle, held.State?.Value);
            return Map(held);
        }, cancellationToken, write: true);

    public Task<UserSubscription> SwitchPlanAsync(BillingCustomer customer, long subscriptionId, string newPlanHandle, CancellationToken cancellationToken) =>
        Run(async ct =>
        {
            var id = ToSdkId(subscriptionId);
            var plans = await LoadPlansAsync(ct);
            var handle = ResolvePlan(plans, newPlanHandle, allowDefault: false);

            using var _ = await LockAsync(customer.Reference, ct);
            var current = await ReadOwnedAsync(customer, id, ct);

            var held = await Settle(
                async () =>
                {
                    var s = await ReadOwnedAsync(customer, id, ct);
                    return string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) && IsLive(s) ? s : null;
                },
                async () =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, cancellationToken: ct);
                    return response.Subscription;
                }, "switch", ct);

            _logger.LogInformation("Subscription {SubscriptionId} of {Reference} moved from {From} to {To}",
                id, customer.Reference, current.Product?.Handle, handle);
            return Map(held);
        }, cancellationToken, write: true);

    public Task<UserSubscription> CancelAsync(BillingCustomer customer, long subscriptionId, CancellationToken cancellationToken) =>
        Run(async ct =>
        {
            var id = ToSdkId(subscriptionId);
            using var _ = await LockAsync(customer.Reference, ct);
            await ReadOwnedAsync(customer, id, ct);

            var held = await Settle(
                async () =>
                {
                    var s = await ReadOwnedAsync(customer, id, ct);
                    return IsEnded(s) ? s : null;
                },
                async () =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                    return response.Subscription;
                }, "cancel", ct);

            _logger.LogInformation("Subscription {SubscriptionId} of {Reference} cancelled, state {State}", id, customer.Reference, held.State?.Value);
            return Map(held);
        }, cancellationToken, write: true);

    // ---------------------------------------------------------------- orchestration helpers

    /// <summary>read -> else write -> after a refusal / transport failure / timeout read again; error only if the read shows nothing.</summary>
    private async Task<Subscription> Settle(Func<Task<Subscription?>> read, Func<Task<Subscription?>> write, string what, CancellationToken ct)
    {
        var held = await read();
        if (held is not null)
        {
            return held;
        }

        try
        {
            var written = await write();
            if (written is not null)
            {
                return written;
            }
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            _logger.LogWarning("{Operation}: write did not complete cleanly ({Failure}); re-reading what the user holds", what, ex.GetType().Name);
            Subscription? after = null;
            try { after = await read(); }
            catch (Exception readEx) when (readEx is SdkException) { /* fall through to the original failure */ }
            if (after is not null)
            {
                _logger.LogWarning("{Operation}: the intent is already held at the provider; treating as success", what);
                return after;
            }
            throw;
        }

        return await read() ?? throw new BillingException(BillingFailureKind.UpstreamFailure, "The billing provider returned an unusable response.");
    }

    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CancellationToken ct)
    {
        var found = await FindCustomerIdAsync(customer.Reference, ct);
        if (found is not null)
        {
            return found.Value;
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = customer.FirstName,
                        LastName = customer.LastName,
                        Email = customer.Email,
                        Reference = customer.Reference
                    }
                }
            }, cancellationToken: ct);
            if (response.Customer?.Id is { } createdId)
            {
                return createdId;
            }
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            _logger.LogWarning("EnsureCustomer: create did not complete cleanly ({Failure}); re-reading", ex.GetType().Name);
            found = await FindCustomerIdAsync(customer.Reference, ct);
            if (found is not null)
            {
                return found.Value;
            }
            throw;
        }

        return await FindCustomerIdAsync(customer.Reference, ct)
               ?? throw new BillingException(BillingFailureKind.UpstreamFailure, "The billing provider returned an unusable response.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; foreign and unknown ids are both "not found".</summary>
    private async Task<Subscription> ReadOwnedAsync(BillingCustomer customer, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            sub = null;
        }

        if (sub is null || !string.Equals(sub.Customer?.Reference, customer.Reference, StringComparison.Ordinal))
        {
            throw new BillingException(BillingFailureKind.NotFound, "Subscription not found.");
        }
        return sub;
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= PlanPageCap; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PlanPageSize
            }, cancellationToken: ct);

            plans.AddRange(items
                .Select(i => i.Product)
                .Where(p => !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value)));

            if (items.Count < PlanPageSize)
            {
                return plans;
            }
        }

        // Never hand back a partial plan list: it would wrongly fail plan-membership checks.
        throw new BillingException(BillingFailureKind.UpstreamFailure, "The plan catalog is too large to be listed completely.");
    }

    private string ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? requested, bool allowDefault = true)
    {
        var wanted = requested?.Trim();
        if (string.IsNullOrEmpty(wanted) && allowDefault)
        {
            wanted = _settings.DefaultPlanHandle;
            if (string.IsNullOrWhiteSpace(wanted))
            {
                // No handle and no configured default: the family's most expensive plan is the default subscribe target.
                wanted = plans.OrderByDescending(p => p.PriceInCents).FirstOrDefault()?.Handle;
            }
        }

        var match = plans.FirstOrDefault(p => string.Equals(p.Handle, wanted, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new BillingException(BillingFailureKind.InvalidRequest,
                string.IsNullOrEmpty(wanted) ? "A plan handle is required." : $"Unknown plan '{wanted}'.");
        }
        return match.Handle;
    }

    // ---------------------------------------------------------------- mapping / state

    private static bool Is(Subscription s, params SubscriptionState[] states) =>
        s.State is { } st && states.Any(x => string.Equals(st.Value, x.Value, StringComparison.OrdinalIgnoreCase));

    private static bool IsEnded(Subscription s) => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired);
    private static bool IsLive(Subscription s) => !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate);

    private static UserSubscription Map(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private static int ToSdkId(long id) =>
        id is > 0 and <= int.MaxValue ? (int)id : throw new BillingException(BillingFailureKind.NotFound, "Subscription not found.");

    // ---------------------------------------------------------------- budget, locks, error translation

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken caller, bool write)
    {
        // Reads also stop when the caller goes away; writes run on the budget alone so a hang-up never cuts
        // one after the provider may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider did not answer in time.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Billing provider unreachable or timed out");
            throw new BillingException(BillingFailureKind.Unavailable, "The billing provider is temporarily unavailable; please retry.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing provider credentials are missing or were rejected");
            throw new BillingException(BillingFailureKind.UpstreamFailure, "The billing service is not available.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Unexpected billing SDK failure");
            throw new BillingException(BillingFailureKind.UpstreamFailure, "The billing service is not available.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = ProviderDetail(ex);
        _logger.LogWarning("Billing provider answered HTTP {Status} for {Method} {Path}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);

        var kind = status switch
        {
            404 => BillingFailureKind.NotFound,
            422 or 400 => BillingFailureKind.Rejected,
            429 => BillingFailureKind.Throttled,
            _ => BillingFailureKind.UpstreamFailure
        };
        var message = kind switch
        {
            BillingFailureKind.NotFound => "Not found.",
            BillingFailureKind.Rejected => string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail!,
            BillingFailureKind.Throttled => "Temporarily unavailable; please retry shortly.",
            _ => "The billing service is not available."
        };
        return new BillingException(kind, message, ex);
    }

    private static string? ProviderDetail(ApiException ex)
    {
        static string? FromList(ErrorListResponseModel? m) => m?.Errors is { Count: > 0 } e ? string.Join("; ", e) : null;
        static string? Raw(RawError r)
        {
            var s = r.ReadAsString();
            return s.Length > 300 ? s[..300] : s;
        }

        return ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.Match(FromList, Raw),
            ApiException<MigrateSubscriptionProductError> e => e.Error.Match(FromList, Raw),
            ApiException<RawError> e => Raw(e.Error),
            _ => null
        };
    }

    private async Task<IDisposable> LockAsync(string key, CancellationToken ct)
    {
        var stripe = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_stripes.Length];
        await stripe.WaitAsync(ct);
        return new Releaser(stripe);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _s;
        public Releaser(SemaphoreSlim s) => _s = s;
        public void Dispose() => Interlocked.Exchange(ref _s, null)?.Release();
    }
}
