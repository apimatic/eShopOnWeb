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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription capability backed by Maxio Advanced Billing (system of record; nothing is stored locally).
/// Customers are keyed by <c>Reference</c> = the eShopOnWeb user id. Every write is sent once (retries off) and
/// settled by a read-back when its outcome is unknown. Per-user work is serialised on a fixed set of locks.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // One shared retries-off RequestOptions: every write (non-GET) goes through this so the SDK never resends it.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(45) };

    // Subscription states that are over for good; anything else is a live (or recoverable) subscription.
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListResult> GetPlansAsync(CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        return await LoadPlansAsync(linked.Token);
    }

    private async Task<PlanListResult> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var batch = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct), "list plans");

            if (batch.Count == 0) break;
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    Price = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    RequiresPaymentMethod = p.RequireCreditCard ?? false,
                });
            }
            if (page >= MaxPlanPages) { truncated = true; break; }
        }
        return new PlanListResult { Plans = plans, Truncated = truncated };
    }

    /// <summary>Invariant I1: the handle must be one the plan list returns for the configured family.</summary>
    private async Task EnsureKnownPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");
        var list = await LoadPlansAsync(ct);
        if (list.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (list.Truncated)
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The plan catalogue is too large to validate the requested plan.");
        throw new SubscriptionException(HttpStatusCode.BadRequest, $"Unknown plan '{planHandle}'.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(CallerIdentity caller, string planHandle, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token; // a hang-up must not cut a write the provider may have acted on

        await EnsureKnownPlanAsync(planHandle, read);

        return await WithTurn(caller.Reference, read, async () =>
        {
            var customerId = await EnsureCustomerAsync(caller, read, write);

            var existing = FindLive(await ListSubscriptionsAsync(customerId, read), planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat user={User} plan={Plan} subscription={Sub}", caller.Reference, planHandle, existing.Id);
                return ToDto(existing);
            }

            var collectionMethod = await GetCollectionMethodAsync(read);
            Subscription? created = null;
            try
            {
                var response = await Call(() => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collectionMethod,
                            }
                        }
                    }, WriteOptions, write), "create subscription", DescribeErrorList);
                created = response.Subscription;
            }
            catch (MaxioCallException ex) when (ex.Kind == FailureKind.Unknown)
            {
                // outcome unknown: fall through to the read-back below
            }

            if (created is not null) return ToDto(created);

            var match = FindLive(await ListSubscriptionsAsync(customerId, write), planHandle);
            if (match is not null) return ToDto(match);
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The outcome of the subscription request is unknown. Check your subscriptions before retrying.");
        });
    }

    // ------------------------------------------------------------- list mine

    public async Task<IReadOnlyList<SubscriptionDto>> GetMineAsync(CallerIdentity caller, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var customerId = await FindCustomerAsync(caller.Reference, linked.Token);
        if (customerId is null) return Array.Empty<SubscriptionDto>();
        var subs = await ListSubscriptionsAsync(customerId.Value, linked.Token);
        return subs.Select(ToDto).ToList();
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(CallerIdentity caller, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token;

        await EnsureKnownPlanAsync(planHandle, read);

        return await WithTurn(caller.Reference, read, async () =>
        {
            var (customerId, current) = await OwnedAsync(caller, subscriptionId, read);
            if (IsEnded(current))
                throw new SubscriptionException(HttpStatusCode.Conflict, "The subscription is no longer active.");
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToDto(current); // already on that plan: the answer

            Subscription? migrated = null;
            try
            {
                var response = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, WriteOptions, write), "switch plan", DescribeErrorList);
                migrated = response.Subscription;
            }
            catch (MaxioCallException ex) when (ex.Kind == FailureKind.Unknown) { }

            if (migrated is not null) return ToDto(migrated);

            var match = (await ListSubscriptionsAsync(customerId, write))
                .FirstOrDefault(s => s.Id == subscriptionId && !IsEnded(s) && s.Product?.Handle == planHandle);
            if (match is not null) return ToDto(match);
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The outcome of the plan switch is unknown. Check your subscriptions before retrying.");
        });
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var read = linked.Token;
        var write = budget.Token;

        return await WithTurn(caller.Reference, read, async () =>
        {
            var (customerId, current) = await OwnedAsync(caller, subscriptionId, read);
            if (IsEnded(current)) return ToDto(current); // already canceled: the answer

            Subscription? canceled = null;
            MaxioCallException? refusal = null;
            try
            {
                var response = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, WriteOptions, write), "cancel subscription", DescribeCancelError);
                canceled = response.Subscription;
            }
            catch (MaxioCallException ex) when (ex.Kind == FailureKind.Unknown || ex.Kind == FailureKind.Refused)
            {
                refusal = ex;
            }

            if (canceled is not null && IsEnded(canceled)) return ToDto(canceled);

            var match = (await ListSubscriptionsAsync(customerId, write)).FirstOrDefault(s => s.Id == subscriptionId);
            if (match is not null && IsEnded(match)) return ToDto(match);
            if (refusal is { Kind: FailureKind.Refused }) throw refusal.ToSubscriptionException();
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The outcome of the cancellation is unknown. Check your subscriptions before retrying.");
        });
    }

    // --------------------------------------------------------------- helpers

    /// <summary>Invariant I2: the subscription must be in the caller's own list and in the configured family.</summary>
    private async Task<(int CustomerId, Subscription Sub)> OwnedAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerAsync(caller.Reference, ct);
        if (customerId is null) throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        var sub = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        if (sub is null) throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        return (customerId.Value, sub);
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct), "read customer");
            return response.Customer.Id;
        }
        catch (MaxioCallException ex) when (ex.Kind == FailureKind.Refused && ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(CallerIdentity caller, CancellationToken read, CancellationToken write)
    {
        var id = await FindCustomerAsync(caller.Reference, read);
        if (id is not null) return id.Value;

        if (string.IsNullOrWhiteSpace(caller.Email))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "The account has no email address, which billing requires.");

        var (first, last) = DeriveNames(caller);
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = caller.Email!,
                            Reference = caller.Reference,
                        }
                    }
                }, WriteOptions, write), "create customer", DescribeCustomerCreateError);
            if (created.Customer.Id is int createdId) return createdId;
        }
        catch (MaxioCallException ex) when (ex.Kind == FailureKind.Unknown || (ex.Kind == FailureKind.Refused && ex.Status == HttpStatusCode.UnprocessableEntity))
        {
            // dropped call, or "reference already taken": settle by reading it back
        }

        var again = await FindCustomerAsync(caller.Reference, write);
        if (again is not null) return again.Value;
        throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "Could not create the billing customer; the outcome is unknown.");
    }

    private static (string First, string Last) DeriveNames(CallerIdentity caller)
    {
        var local = (caller.Email ?? caller.UserName).Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "Customer");
        if (parts.Length == 1) return (Cap(parts[0]), "Customer");
        return (Cap(parts[0]), string.Join(" ", parts.Skip(1).Select(Cap)));
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct), "list subscriptions");
        return list
            .Select(r => r.Subscription)
            .Where(s => s is not null && s.Id is not null
                        && string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle?.Trim(), StringComparison.Ordinal))
            .Select(s => s!)
            .ToList();
    }

    private static bool IsEnded(Subscription s) => s.State is not null && EndedStates.Contains(s.State.Value);

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => !IsEnded(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value ?? "",
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    private async Task<T> WithTurn<T>(string key, CancellationToken ct, Func<Task<T>> work)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    // ------------------------------------------------- SDK failure ladder

    private CollectionMethod? _collectionMethod;
    private readonly SemaphoreSlim _siteGate = new(1, 1);

    /// <summary>
    /// Plans need no card, so signups are not collected automatically: Relationship Invoicing sites take
    /// 'remittance', statement-based sites take 'invoice'. Site type is read once and cached for the process.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is not null) return _collectionMethod;
        await _siteGate.WaitAsync(ct);
        try
        {
            if (_collectionMethod is not null) return _collectionMethod;
            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct), "read site");
            _collectionMethod = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site collection method for card-less signups: {Method}", _collectionMethod.Value);
            return _collectionMethod;
        }
        finally { _siteGate.Release(); }
    }

    private static string? DescribeErrorList(Exception ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => null,
    };

    private static string? DescribeCancelError(Exception ex) => ex switch
    {
        ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u)
            && u.TryGetErrorListResponseModel(out var m) => string.Join("; ", m.Errors),
        _ => null,
    };

    private static string? DescribeCustomerCreateError(Exception ex) => null;

    /// <summary>One boundary for every SDK call: converts SDK failures into <see cref="MaxioCallException"/> with a caller-safe message.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, string operation, Func<Exception, string?>? describe = null)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio {Operation}: unreadable response (HTTP {Status})", operation, status);
            if (status is >= 200 and < 300)
                throw new MaxioCallException(FailureKind.Unknown, ex.StatusCode, $"Maxio returned an unreadable response ({operation}).", ex);
            throw Classify(ex.StatusCode, "Billing provider rejected the request.", operation, ex);
        }
        catch (ApiException ex)
        {
            var detail = describe?.Invoke(ex);
            _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Detail}", operation, (int)ex.StatusCode, detail);
            throw Classify(ex.StatusCode, detail ?? "Billing provider rejected the request.", operation, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new MaxioCallException(FailureKind.Unknown, null, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} unreachable", operation);
            throw new MaxioCallException(FailureKind.Unknown, null, "Billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or rejected", operation);
            throw new MaxioCallException(FailureKind.Unavailable, null, "Billing provider is unavailable.", ex);
        }
    }

    private static MaxioCallException Classify(HttpStatusCode status, string message, string operation, Exception inner)
    {
        var code = (int)status;
        // our credentials / our quota / the provider failing: not the caller's fault
        if (code is 401 or 403 or 429 || code >= 500)
            return new MaxioCallException(FailureKind.Unavailable, status, "Billing provider is unavailable.", inner);
        return new MaxioCallException(FailureKind.Refused, status, message, inner);
    }
}

internal enum FailureKind { Refused, Unavailable, Unknown }

/// <summary>Internal SDK-failure type. <see cref="FailureKind.Unknown"/> = a write may or may not have taken effect.</summary>
internal sealed class MaxioCallException : Exception
{
    public FailureKind Kind { get; }
    public HttpStatusCode? Status { get; }

    public MaxioCallException(FailureKind kind, HttpStatusCode? status, string message, Exception inner) : base(message, inner)
    {
        Kind = kind;
        Status = status;
    }

    public SubscriptionException ToSubscriptionException() => Kind switch
    {
        FailureKind.Refused => new SubscriptionException(
            Status == HttpStatusCode.NotFound ? HttpStatusCode.NotFound
            : Status == HttpStatusCode.UnprocessableEntity ? HttpStatusCode.UnprocessableEntity
            : HttpStatusCode.BadRequest, Message, this),
        FailureKind.Unavailable => new SubscriptionException(
            Status == HttpStatusCode.TooManyRequests ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway, Message, this),
        _ => new SubscriptionException(HttpStatusCode.GatewayTimeout, Message, this),
    };
}
