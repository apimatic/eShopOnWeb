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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription use cases on top of Maxio Advanced Billing (the system of record). Nothing is persisted
/// locally: the eShop user maps to a Maxio customer through the customer's <c>reference</c>.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;

    /// <summary>Whole-call budget of one endpoint request, enforced on every Maxio call it makes.</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    /// <summary>Every write goes through this: the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly SubscriptionTurns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        SubscriptionTurns turns, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run(async (read, _) => (IReadOnlyList<PlanDto>)(await LoadPlans(read)).Select(ToPlanDto).ToList(), ct);

    /// <summary>The non-archived plans of the configured family. Never truncated: error rather than a partial list.</summary>
    private async Task<List<Product>> LoadPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await Read(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct));

            plans.AddRange(items.Select(i => i.Product)
                .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (items.Count < PlanPageSize)
                return plans;
        }

        throw new SubscriptionException(502, "The plan catalog is too large to list completely.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run(async (read, write) =>
        {
            var plan = await RequirePlan(planHandle, read);
            return await _turns.Take(userName, async () =>
            {
                var customerId = await EnsureCustomer(userName, read, write);

                // A second request for a plan the caller already holds live is a repeat: answer with it.
                var existing = await FindLiveSubscription(customerId, plan.Handle!, read);
                if (existing is not null)
                    return (ToDto(existing, plan), false);

                var created = await WriteOnce("CreateSubscription",
                    async ct2 =>
                    {
                        var r = await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = plan.Handle,
                                        CustomerId = customerId,
                                        // The plans need no stored payment method: bill by invoice (the customer pays
                                        // it themselves) rather than requiring a card at signup.
                                        PaymentCollectionMethod = CollectionMethod.Remittance,
                                    },
                                },
                            }, SendOnce, ct2);
                        return r.Subscription ?? throw new ResponseShapeException();
                    },
                    ct2 => FindLiveSubscription(customerId, plan.Handle!, ct2),
                    write);

                _logger.LogInformation("Subscribed customer {CustomerId} to plan {Plan} (subscription {SubscriptionId}).",
                    customerId, plan.Handle, created.Id);
                return (ToDto(created, plan), true);
            }, read);
        }, ct);

    // --------------------------------------------------------------- listing

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Run(async (read, _) =>
        {
            var customerId = await FindCustomerId(userName, read);
            if (customerId is null)
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();

            var subs = await Read(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: read));

            return (IReadOnlyList<SubscriptionDto>)subs
                .Select(s => s.Subscription)
                .Where(s => s is { Id: not null, State: not null, Product: not null } && s.Customer?.Id == customerId)
                .Select(s => ToDto(s!, null))
                .ToList();
        }, ct);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(async (read, write) =>
        {
            var plan = await RequirePlan(planHandle, read);
            return await _turns.Take(userName, async () =>
            {
                var current = await RequireOwnedSubscription(userName, subscriptionId, read);
                if (!IsLive(current.State))
                    throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");

                // Already on the requested plan: this is a repeat, the record in that state is the answer.
                if (current.Product!.Handle == plan.Handle)
                    return ToDto(current, plan);

                var moved = await WriteOnce("MigrateSubscriptionProduct",
                    async ct2 =>
                    {
                        var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                                },
                            }, SendOnce, ct2);
                        return r.Subscription ?? throw new ResponseShapeException();
                    },
                    async ct2 =>
                    {
                        var s = await ReadSubscription(subscriptionId, ct2);
                        return s.Product?.Handle == plan.Handle && IsLive(s.State) ? s : null;
                    },
                    write);

                _logger.LogInformation("Switched subscription {SubscriptionId} to plan {Plan}.", subscriptionId, plan.Handle);
                return ToDto(moved, plan);
            }, read);
        }, ct);

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(async (read, write) =>
            await _turns.Take(userName, async () =>
            {
                var current = await RequireOwnedSubscription(userName, subscriptionId, read);
                if (current.State == SubscriptionState.Canceled)
                    return ToDto(current, null); // already in the state the write leaves it

                var canceled = await WriteOnce("CancelSubscription",
                    async ct2 =>
                    {
                        // No body: cancels immediately.
                        var r = await _client.SubscriptionStatus.CancelSubscription(
                            new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, ct2);
                        return r.Subscription ?? throw new ResponseShapeException();
                    },
                    async ct2 =>
                    {
                        var s = await ReadSubscription(subscriptionId, ct2);
                        return s.State == SubscriptionState.Canceled ? s : null;
                    },
                    write);

                _logger.LogInformation("Canceled subscription {SubscriptionId}.", subscriptionId);
                return ToDto(canceled, null);
            }, read), ct);

    // --------------------------------------------------------------- helpers

    private async Task<Product> RequirePlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var plans = await LoadPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            _logger.LogWarning("Rejected unknown plan handle {Plan}.", planHandle);
            throw new SubscriptionException(400, $"'{planHandle}' is not a plan offered here.");
        }
        return plan;
    }

    /// <summary>The caller's Maxio customer id, or null when they have none. Never creates one.</summary>
    private async Task<int?> FindCustomerId(string userName, CancellationToken ct)
    {
        try
        {
            var r = await Read(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct));
            if (r.Customer.Id is null ||
                !string.Equals(r.Customer.Reference, userName, StringComparison.OrdinalIgnoreCase))
                throw new SubscriptionException(502, "Billing returned an unexpected customer.");
            return r.Customer.Id;
        }
        catch (SubscriptionException e) when (e.InnerException is ApiException<RawError> { StatusCode: HttpStatusCode.NotFound })
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string userName, CancellationToken read, CancellationToken write)
    {
        var existing = await FindCustomerId(userName, read);
        if (existing is not null)
            return existing.Value;

        var (first, last) = SplitName(userName);
        var customer = await WriteOnce("CreateCustomer",
            async ct2 =>
            {
                var r = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = userName,
                                Reference = userName,
                            },
                        },
                    }, SendOnce, ct2);
                return r.Customer;
            },
            async ct2 =>
            {
                var id = await FindCustomerId(userName, ct2);
                return id is null ? null : new Customer { Id = id };
            },
            write);

        return customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await Read(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return subs.Select(s => s.Subscription)
            .FirstOrDefault(s => s is { Product: not null } && s.Customer?.Id == customerId &&
                                 s.Product.Handle == planHandle && IsLive(s.State));
    }

    private async Task<Subscription> ReadSubscription(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await Read(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
            var s = r.Subscription;
            if (s is null || s.Id is null || s.State is null || s.Product is null)
                throw new SubscriptionException(502, "Billing returned an incomplete subscription.");
            return s;
        }
        catch (SubscriptionException e) when (e.StatusCode == 404)
        {
            throw new SubscriptionException(404, "Subscription not found.", e);
        }
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; anything else is a 404.</summary>
    private async Task<Subscription> RequireOwnedSubscription(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(userName, ct);
        if (customerId is null)
            throw new SubscriptionException(404, "Subscription not found.");
        var sub = await ReadSubscription(subscriptionId, ct);
        if (sub.Customer?.Id != customerId)
        {
            _logger.LogWarning("Subscription {SubscriptionId} refused: not owned by the caller.", subscriptionId);
            throw new SubscriptionException(404, "Subscription not found.");
        }
        return sub;
    }

    private static bool IsLive(SubscriptionState? state) =>
        state is not null && state != SubscriptionState.Canceled && state != SubscriptionState.Expired &&
        state != SubscriptionState.FailedToCreate;

    private static (string First, string Last) SplitName(string userName)
    {
        var local = userName.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (userName, userName);
        return parts.Length == 1 ? (parts[0], parts[0]) : (parts[0], string.Join(' ', parts.Skip(1)));
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s, Product? plan) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value ?? string.Empty,
        PlanHandle = s.Product?.Handle ?? plan?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? plan?.Name ?? string.Empty,
        PriceInCents = s.Product?.PriceInCents ?? plan?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ------------------------------------------------- budget & error plumbing

    private sealed class ResponseShapeException : Exception { }

    /// <summary>
    /// Runs one use case on the call budget. Reads see the caller's abort token too; writes run on the
    /// budget alone so a hang-up never cuts a write after Maxio may have acted.
    /// </summary>
    private async Task<T> Run<T>(Func<CancellationToken, CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, budget.Token);
        try
        {
            return await work(read.Token, budget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "Billing did not answer in time.");
        }
    }

    private async Task<T> Read<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Sends a write once. After a dropped connection / timeout / unreadable 2xx, or a 422 refusal (e.g. "already
    /// exists / canceled"), one read shows whether this write took effect: a match is the success.
    /// Any other error answer stands and the write is never resent.
    /// </summary>
    private async Task<T> WriteOnce<T>(string operation, Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct) where T : class
    {
        try
        {
            return await write(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (IsAmbiguous(ex) || IsRefusal(ex)))
        {
            _logger.LogWarning(ex, "{Operation} outcome unclear ({Kind}); reading back once.", operation, ex.GetType().Name);
            var found = await settle(ct);
            if (found is not null)
            {
                _logger.LogInformation("{Operation} had taken effect; answering with the existing record.", operation);
                return found;
            }
            throw IsAmbiguous(ex)
                ? new SubscriptionException(502, "The outcome of the request is unknown; check your subscriptions before retrying.", ex)
                : Translate(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SubscriptionException)
        {
            throw Translate(ex);
        }
    }

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException ||
        ex is ResponseShapeException ||
        ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    private static bool IsRefusal(Exception ex) => ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity };

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case SubscriptionException s:
                return s;
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out.");
                return new SubscriptionException(504, "Billing did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio is unreachable.");
                return new SubscriptionException(503, "Billing is temporarily unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or could not be applied.");
                return new SubscriptionException(502, "Billing is unavailable.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var detail = DescribeRefusal(api);
                _logger.LogWarning(ex, "Maxio answered {Status} for {Method} {Uri}: {Detail}", status, api.Method, api.RequestUri, detail);
                return status switch
                {
                    401 or 403 => new SubscriptionException(502, "Billing is unavailable.", ex),
                    429 => new SubscriptionException(503, "Billing is temporarily busy.", ex),
                    404 => new SubscriptionException(404, "Not found.", ex),
                    >= 400 and < 500 => new SubscriptionException(status, detail ?? "Billing rejected the request.", ex),
                    _ => new SubscriptionException(502, "Billing returned an error.", ex),
                };
            }
            case ResponseShapeException:
                return new SubscriptionException(502, "Billing returned an unexpected response.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure talking to Maxio.");
                return new SubscriptionException(502, "Billing returned an unexpected response.", ex);
        }
    }

    /// <summary>Maxio's validation messages, when its refusal carries them (typed 422 bodies only).</summary>
    private static string? DescribeRefusal(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                errors = l.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                errors = l.Errors; break;
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var c) &&
                                                              c.TryGetErrorListResponseModel(out var l):
                errors = l.Errors; break;
        }
        return errors is { Count: > 0 } ? string.Join("; ", errors) : null;
    }
}
