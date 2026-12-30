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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription use cases on top of Maxio (system of record). Nothing is stored locally:
/// the eShop user maps to a Maxio customer through a deterministic customer reference.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private const string ReferencePrefix = "eshop:";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Writes are sent exactly once: the SDK must never resend them.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    // Maxio allows few concurrent calls per site (business rule every-request.23).
    private static readonly SemaphoreSlim Concurrency = new(4, 4);

    // Fixed set of locks picked by key hash: two copies of one repeat write take turns.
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

    public static string ReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- plans

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        var (products, complete) = await ReadPlansAsync(ct);
        return new PlanList(products.Select(ToPlan).ToList(), complete);
    }

    private async Task<(List<Product> Plans, bool Complete)> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await Read(c => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = p,
                    PerPage = PerPage
                }, cancellationToken: c), ct, "ListProductsForProductFamily");
            plans.AddRange(items.Select(i => i.Product).Where(x => x is { Handle: not null, ArchivedAt: null })!);
            if (items.Count == 0) return (plans, true);
            if (items.Count < PerPage) return (plans, true);
        }
        return (plans, false);
    }

    private async Task<HashSet<string>> OfferedHandlesAsync(CancellationToken ct)
    {
        var (plans, complete) = await ReadPlansAsync(ct);
        if (!complete)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Cannot verify the plan list right now.");
        return plans.Select(p => p.Handle!).ToHashSet(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "A plan handle is required.");

        var reference = ReferenceFor(who.UserName);
        return await Turn(reference, async () =>
        {
            if (!(await OfferedHandlesAsync(ct)).Contains(planHandle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "That plan is not offered.");

            var customerId = await EnsureCustomerAsync(who, reference, ct);

            // Repeat check: an already-live subscription to this plan is the answer.
            var existing = await FindLiveAsync(customerId, planHandle, ct);
            if (existing != null) return existing;

            try
            {
                var created = await Write(c => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerReference = reference,
                                // Plans do not collect a card: bill by invoice (remittance), no payment method on file needed.
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    }, WriteOnce, c), "CreateSubscription");
                return ToSubscription(created.Subscription);
            }
            catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.UnknownOutcome)
            {
                var found = await FindLiveAsync(customerId, planHandle, ct, afterUnknown: true);
                if (found != null) return found;
                throw;
            }
        }, ct);
    }

    private async Task<int> EnsureCustomerAsync(SubscriberIdentity who, string reference, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;

        var (first, last) = SplitName(who);
        try
        {
            var created = await Write(c => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = who.Email,
                        Reference = reference
                    }
                }
            }, WriteOnce, c), "CreateCustomer");
            return created.Customer?.Id
                ?? throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Customer id missing from response.");
        }
        catch (SubscriptionException ex) when (ex.Failure is SubscriptionFailure.UnknownOutcome or SubscriptionFailure.Rejected)
        {
            // dropped call, or "already exists": the read decides.
            var found = await TryReadCustomerAsync(reference, ct);
            if (found != null) return found.Value;
            throw;
        }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Read(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct, "ReadCustomerByReference");
            return r.Customer?.Id;
        }
        catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.NotFound)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct, bool afterUnknown = false)
    {
        var (subs, complete) = await ListForCustomerAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => s.PlanHandle == planHandle && IsLive(s.State));
        if (match != null) return match;
        if (!complete)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Cannot verify existing subscriptions right now.");
        return null;
    }

    // ---------------------------------------------------------------- reads

    public async Task<SubscriptionList> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        var customerId = await TryReadCustomerAsync(ReferenceFor(userName), ct);
        if (customerId == null) return new SubscriptionList(Array.Empty<SubscriptionDto>(), true);
        var (subs, complete) = await ListForCustomerAsync(customerId.Value, ct);
        return new SubscriptionList(subs, complete);
    }

    private async Task<(List<SubscriptionDto> Subs, bool Complete)> ListForCustomerAsync(int customerId, CancellationToken ct)
    {
        var all = new List<SubscriptionDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await Read(c => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = p,
                PerPage = PerPage
            }, cancellationToken: c), ct, "ListSubscriptions");
            all.AddRange(items.Select(i => ToSubscription(i.Subscription)));
            if (items.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newPlanHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "A plan handle is required.");

        return await Turn("sub:" + subscriptionId, async () =>
        {
            var offered = await OfferedHandlesAsync(ct);
            if (!offered.Contains(newPlanHandle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "That plan is not offered.");

            var current = await ReadOwnedAsync(userName, subscriptionId, ct);
            if (current.PlanHandle == null || !offered.Contains(current.PlanHandle))
                throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
            if (!IsLive(current.State))
                throw new SubscriptionException(SubscriptionFailure.Conflict, "Subscription is not active.");
            if (current.PlanHandle == newPlanHandle) return current;

            try
            {
                var migrated = await Write(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle }
                        }
                    }, WriteOnce, c), "MigrateSubscriptionProduct");
                return ToSubscription(migrated.Subscription);
            }
            catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.UnknownOutcome)
            {
                var after = await ReadOwnedAsync(userName, subscriptionId, ct);
                if (after.PlanHandle == newPlanHandle && IsLive(after.State)) return after;
                throw;
            }
        }, ct);
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        return await Turn("sub:" + subscriptionId, async () =>
        {
            var current = await ReadOwnedAsync(userName, subscriptionId, ct);
            if (IsCanceled(current.State)) return current;

            try
            {
                var canceled = await Write(c => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOnce, c), "CancelSubscription");
                return ToSubscription(canceled.Subscription);
            }
            catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.UnknownOutcome)
            {
                var after = await ReadOwnedAsync(userName, subscriptionId, ct);
                if (IsCanceled(after.State)) return after;
                throw;
            }
        }, ct);
    }

    // Reads the subscription and proves it belongs to the caller; absent and foreign look identical.
    private async Task<SubscriptionDto> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
        SubscriptionResponse r;
        try
        {
            r = await Read(c => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c), ct, "ReadSubscription");
        }
        catch (SubscriptionException ex) when (ex.Failure == SubscriptionFailure.NotFound)
        {
            throw notFound;
        }
        var sub = r.Subscription;
        if (sub?.Customer?.Reference == null
            || !string.Equals(sub.Customer.Reference, ReferenceFor(userName), StringComparison.Ordinal))
            throw notFound;
        return ToSubscription(sub);
    }

    // ------------------------------------------------------------- plumbing

    private static bool IsCanceled(string? state) => state == "canceled";

    private static bool IsLive(string? state) => state is not ("canceled" or "expired" or "failed_to_create");

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToSubscription(Subscription? s)
    {
        if (s?.Id == null)
            throw new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Maxio returned an unreadable subscription.");
        return new SubscriptionDto
        {
            Id = s.Id.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents,
            State = s.State?.Value,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
    }

    private static (string First, string Last) SplitName(SubscriberIdentity who)
    {
        var local = (who.Email.Contains('@') ? who.Email[..who.Email.IndexOf('@')] : who.UserName).Trim();
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        return (first, last);
    }

    private async Task<T> Turn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = Locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    // A read: bounded by the budget and aborted with the caller.
    private Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, string op)
        => Call(call, ct, op, write: false);

    // A write: bounded by the budget only, so a hang-up never cuts it after Maxio may have acted.
    private Task<T> Write<T>(Func<CancellationToken, Task<T>> call, string op)
        => Call(call, CancellationToken.None, op, write: true);

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, string op, bool write)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        await Concurrency.WaitAsync(cts.Token);
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("Maxio {Operation} succeeded", op);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not SubscriptionException)
        {
            throw Translate(ex, op, write);
        }
        finally
        {
            Concurrency.Release();
        }
    }

    private SubscriptionException Translate(Exception ex, string op, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning("Maxio {Operation} answered {Status} {Detail}", op, status, detail);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Billing response could not be read.", ex);
                return status switch
                {
                    404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex),
                    401 or 403 or 429 => new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex),
                    409 => new SubscriptionException(SubscriptionFailure.Rejected, "Billing refused the request.", ex),
                    422 => new SubscriptionException(SubscriptionFailure.Rejected, "Billing refused the request.", ex),
                    >= 400 and < 500 => new SubscriptionException(SubscriptionFailure.BadRequest, "Billing refused the request.", ex),
                    _ => new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex)
                };
            case SdkException or OperationCanceledException:
                _logger.LogError(ex, "Maxio {Operation} failed without an answer", op);
                return write
                    ? new SubscriptionException(SubscriptionFailure.UnknownOutcome, "The outcome of the billing request is unknown.", ex)
                    : new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Maxio {Operation} failed", op);
                return new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex);
        }
    }

    private static string Detail(ApiException api)
    {
        switch (api)
        {
            case ApiException<RawError> raw:
                return Truncate(raw.Error.ReadAsString());
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e
                when e.Error.TryGetErrorListResponseModel(out var l):
                return Truncate(string.Join("; ", l.Errors));
            case ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e
                when e.Error.TryGetErrorListResponseModel(out var l):
                return Truncate(string.Join("; ", l.Errors));
            default:
                return "";
        }
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
