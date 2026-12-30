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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Subscriber who, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Subscriber who, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(Subscriber who, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(Subscriber who, int subscriptionId);
}

/// <summary>
/// Maxio Advanced Billing is the system of record: nothing is persisted locally. The Maxio customer reference
/// is the eShopOnWeb user id; subscriptions are located through that customer.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPlanPages = 10;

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

    // ---------- plans ----------

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Guard(budget => ReadPlansAsync(budget), ct, write: false);

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var list = new PlanList();
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = page, PerPage = PerPage },
                    cancellationToken: ct);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The configured family does not exist on this site: a deployment fault, not the caller's.
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "The configured product family was not found.", ex);
            }

            if (items.Count == 0) return list;
            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                list.Plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }
            if (items.Count < PerPage) return list;
        }
        list.Truncated = true;
        return list;
    }

    /// <summary>Invariant: a plan handle supplied by a caller must be one this application offers.</summary>
    private async Task<PlanDto> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "A plan handle is required.");
        var offered = await ReadPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        return plan ?? throw new SubscriptionException(SubscriptionFailure.BadRequest, $"'{planHandle}' is not an available plan.");
    }

    // ---------- subscribe ----------

    public Task<SubscriptionDto> SubscribeAsync(Subscriber who, string planHandle) =>
        Guard(async budget =>
        {
            await RequireOfferedPlanAsync(planHandle, budget);
            var customer = await EnsureCustomerAsync(who, budget);
            var customerId = customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned a customer without an id.");

            var sub = await _converge.Once($"subscription:{who.UserId}:{planHandle}",
                async c => (await ListCustomerSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)),
                async c => (await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = $"{who.UserId}:{planHandle}",
                                PaymentCollectionMethod = CollectionMethodFromSettings()
                            }
                        }
                    }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription."),
                budget);
            _logger.LogInformation("Subscribe settled: subscription {SubscriptionId} plan {Plan} state {State}", sub.Id, planHandle, sub.State?.Value);
            return ToDto(sub);
        }, CancellationToken.None, write: true, DescribeWrite);

    private Task<Customer> EnsureCustomerAsync(Subscriber who, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(who.Email))
            throw new SubscriptionException(SubscriptionFailure.Refused, "The account has no email address, which billing requires.");

        return _converge.Once($"customer:{who.UserId}",
            c => FindCustomerAsync(who.UserId, c),
            async c =>
            {
                var (first, last) = SplitName(who);
                var created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = who.Email!,
                                Reference = who.UserId
                            }
                        }
                    }, cancellationToken: c);
                return created.Customer ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no customer.");
            }, ct);
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = found.Customer;
            return c is not null && string.Equals(c.Reference, userId, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static (string First, string Last) SplitName(Subscriber who)
    {
        var local = (who.Email ?? who.UserName).Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Customer";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1).Select(Cap)) : who.UserName;
        return (first, last);
    }

    // ---------- read ----------

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Subscriber who, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async budget =>
        {
            var customer = await FindCustomerAsync(who.UserId, budget);
            if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
            return (await ListCustomerSubscriptionsAsync(id, budget)).Select(ToDto).ToList();
        }, ct, write: false);

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    /// <summary>Invariant: a subscription id from the route must belong to the caller (404 otherwise).</summary>
    private async Task<Subscription> RequireOwnedAsync(Subscriber who, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(who.UserId, ct);
        if (customer?.Id is int id)
        {
            var mine = (await ListCustomerSubscriptionsAsync(id, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (mine is not null) return mine;
        }
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---------- switch ----------

    public Task<SubscriptionDto> SwitchAsync(Subscriber who, int subscriptionId, string planHandle) =>
        Guard(async budget =>
        {
            var current = await RequireOwnedAsync(who, subscriptionId, budget);
            await RequireOfferedPlanAsync(planHandle, budget);
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToDto(current);

            var sub = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async c =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription;
                    return s is not null && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) ? s : null;
                },
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription."),
                budget);
            _logger.LogInformation("Switch settled: subscription {SubscriptionId} plan {Plan}", sub.Id, planHandle);
            return ToDto(sub);
        }, CancellationToken.None, write: true, DescribeWrite);

    // ---------- cancel ----------

    public Task<SubscriptionDto> CancelAsync(Subscriber who, int subscriptionId) =>
        Guard(async budget =>
        {
            var current = await RequireOwnedAsync(who, subscriptionId, budget);
            if (current.State == SubscriptionState.Canceled) return ToDto(current);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription;
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                async c => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription."),
                budget);
            _logger.LogInformation("Cancel settled: subscription {SubscriptionId} state {State}", sub.Id, sub.State?.Value);
            return ToDto(sub);
        }, CancellationToken.None, write: true, DescribeWrite);

    // ---------- helpers ----------

    private CollectionMethod CollectionMethodFromSettings() =>
        CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m) && m is not null
            ? m : throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is misconfigured.");

    private static bool IsLive(Subscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled
        && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate
        && s.State != SubscriptionState.TrialEnded;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod
    };

    /// <summary>Provider error text of a refused write, read from each operation's typed error body.</summary>
    private static string? DescribeWrite(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l): return Join(l.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l): return Join(l.Errors);
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var c): return "Customer refused by billing.";
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u):
                return u.TryGetErrorListResponseModel(out var l2) ? Join(l2.Errors) : null;
            default: return null;
        }
        static string Join(IReadOnlyList<string> errs) => string.Join("; ", errs);
    }

    /// <summary>
    /// The one place SDK failures become caller-safe ones, and where the whole-call budget is enforced.
    /// Reads link the caller's token to the budget; writes run on the budget alone so a hang-up never cuts
    /// a write Maxio may already be carrying out (the caller's retry then finds the record).
    /// </summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct, bool write,
        Func<ApiException, string?>? describe = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable billing response (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = describe?.Invoke(ex);
            if (status >= 500) _logger.LogError(ex, "Billing error HTTP {Status}", status);
            else _logger.LogWarning("Billing refused: HTTP {Status} {Detail}", status, detail);
            throw status switch
            {
                404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found in billing.", ex),
                401 or 403 or 429 or >= 500 => new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable.", ex),
                _ => new SubscriptionException(SubscriptionFailure.Refused, detail ?? "Billing refused the request.", ex)
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing unreachable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials missing or rejected");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is unavailable.", ex);
        }
    }
}
