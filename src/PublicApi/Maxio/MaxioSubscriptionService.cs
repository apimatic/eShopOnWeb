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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing against Maxio Advanced Billing (system of record).
/// Reads keep the client's retries; every write passes <see cref="SendOnce"/> and is reconciled by a read.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Writes are never resent by the SDK.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly StripedLocks _locks;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        StripedLocks locks, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _locks = locks;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        return await Guard(() => FetchOfferedPlans(cts.Token));
    }

    private async Task<List<PlanDto>> FetchOfferedPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name, p.Description, cents, cents / 100m, p.Interval,
                    p.IntervalUnit?.Value));
            }

            if (items.Count < PerPage) return plans;
        }
    }

    private async Task<string> RequireOfferedPlan(string? requested, CancellationToken ct)
    {
        var handle = string.IsNullOrWhiteSpace(requested) ? _options.DefaultPlanHandle : requested;
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var offered = await FetchOfferedPlans(ct);
        if (!offered.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            throw new SubscriptionException(400, $"'{handle}' is not an available plan.");
        return handle;
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        return await Guard(async () =>
        {
            var plan = await RequireOfferedPlan(planHandle, token);
            // one turn per user: customer creation and subscription creation never interleave for a user
            return await _locks.RunAsync("user:" + userName, async () =>
            {
                var customerId = await EnsureCustomer(userName, token);

                var existing = await FindLive(customerId, plan, token);
                if (existing is not null)
                {
                    _logger.LogInformation("Subscribe: existing live subscription {SubscriptionId} on {Plan}", existing.Id, plan);
                    return ToDto(existing);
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
                                    ProductHandle = plan,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = CollectionMethodFor(_options),
                                },
                            },
                        }, SendOnce, token);
                    var sub = created.Subscription
                        ?? throw new SubscriptionException(502, "Billing system returned no subscription.");
                    _logger.LogInformation("Subscribe: created subscription {SubscriptionId} on {Plan}", sub.Id, plan);
                    return ToDto(sub);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var found = await FindLive(customerId, plan, token);
                    if (found is not null) return ToDto(found);
                    throw;
                }
            }, token);
        });
    }

    private async Task<Subscription?> FindLive(int customerId, string plan, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null && IsLive(s) && s.Product?.Handle == plan);
    }

    private async Task<int> EnsureCustomer(string userName, CancellationToken ct)
    {
        var existing = await TryReadCustomer(userName, ct);
        if (existing is not null) return existing.Value;

        var (first, last, email) = IdentityFor(userName);
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first, LastName = last, Email = email, Reference = userName,
                    },
                },
            }, SendOnce, ct);
            return created.Customer.Id ?? throw new SubscriptionException(502, "Billing system returned no customer id.");
        }
        catch (Exception ex) when (IsUnknownOutcome(ex) || (ex is ApiException api && (int)api.StatusCode == 422))
        {
            var found = await TryReadCustomer(userName, ct);
            if (found is not null) return found.Value;
            throw;
        }
    }

    private async Task<int?> TryReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            if (!string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal)) return null;
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ----------------------------------------------------------- my subs

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        return await Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            var customerId = await TryReadCustomer(userName, cts.Token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: cts.Token);
            return subs.Select(s => s.Subscription).Where(s => s is not null).Select(s => ToDto(s!)).ToList();
        });
    }

    // -------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        return await Guard(async () =>
        {
            var plan = await RequireOfferedPlan(planHandle, token);
            return await _locks.RunAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwned(userName, subscriptionId, token);
                if (current.Product?.Handle == plan && IsLive(current)) return ToDto(current);

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan },
                            },
                        }, SendOnce, token);
                    var sub = migrated.Subscription ?? await ReadOwned(userName, subscriptionId, token);
                    _logger.LogInformation("Switch: subscription {SubscriptionId} moved to {Plan}", subscriptionId, plan);
                    return ToDto(sub);
                }
                catch (ApiException<MigrateSubscriptionProductError> ex)
                {
                    var after = await TryReadOwned(userName, subscriptionId, token);
                    if (after is not null && after.Product?.Handle == plan && IsLive(after)) return ToDto(after);
                    throw Refusal(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null, ex);
                }
                catch (Exception ex) when (IsUnknownOutcome(ex))
                {
                    var after = await ReadOwned(userName, subscriptionId, token);
                    if (after.Product?.Handle == plan && IsLive(after)) return ToDto(after);
                    throw;
                }
            }, token);
        });
    }

    // -------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = WriteBudget();
        var token = cts.Token;
        return await Guard(() => _locks.RunAsync("sub:" + subscriptionId, async () =>
        {
            var current = await ReadOwned(userName, subscriptionId, token);
            if (IsCanceled(current)) return ToDto(current);

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, token);
                var sub = canceled.Subscription ?? await ReadOwned(userName, subscriptionId, token);
                _logger.LogInformation("Cancel: subscription {SubscriptionId} canceled", subscriptionId);
                return ToDto(sub);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity })
            {
                var after = await ReadOwned(userName, subscriptionId, token);
                if (IsCanceled(after)) return ToDto(after);
                throw;
            }
        }, token));
    }

    // ------------------------------------------------------------- helpers

    /// <summary>Reads the subscription; one that is absent or not the caller's is a plain 404.</summary>
    private async Task<Subscription> ReadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        var sub = await TryReadOwned(userName, subscriptionId, ct);
        if (sub is null) throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> TryReadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            var sub = r.Subscription;
            if (sub is null) return null;
            if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            {
                _logger.LogWarning("Ownership mismatch: user {User} asked for subscription {SubscriptionId}", userName, subscriptionId);
                return null;
            }
            return sub;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodFor(MaxioOptions o) =>
        !string.IsNullOrWhiteSpace(o.PaymentCollectionMethod)
        && MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out var m) && m is not null
            ? m
            : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance;

    private static bool IsLive(Subscription s) =>
        s.State is not null && (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    private static bool IsCanceled(Subscription s) => s.State is not null && s.State == SubscriptionState.Canceled;

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkConnectionException;  // includes SdkTimeoutException

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name,
            cents, cents / 100m, s.NextAssessmentAt, s.CanceledAt);
    }

    private static (string First, string Last, string Email) IdentityFor(string userName)
    {
        var at = userName.IndexOf('@');
        var first = at > 0 ? userName[..at] : userName;
        var email = at > 0 ? userName : userName + "@eshoponweb.invalid";
        return (first, "Shopper", email);
    }

    private static CancellationTokenSource ReadBudget(CancellationToken caller)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Budget);
        return cts;
    }

    // a write runs on the budget alone, so a client hang-up never cuts it after Maxio may have acted
    private static CancellationTokenSource WriteBudget() => new(Budget);

    private static SubscriptionException Refusal(HttpStatusCode status, ErrorListResponseModel? list, Exception inner)
    {
        var detail = list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : "The billing system refused the request.";
        return new SubscriptionException(status == HttpStatusCode.NotFound ? 404 : 422, detail, inner);
    }

    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Refusal(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? m : null, ex);
        }
        catch (ApiException ex) { throw Translate(ex); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time; the outcome is unknown.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing system is unreachable; the outcome may be unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            // budget elapsed (a caller abort on a read ends the request anyway)
            throw new SubscriptionException(504, "The billing system did not answer in time; the outcome is unknown.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var code = (int)ex.StatusCode;
        string? raw = ex is ApiException<RawError> r ? Truncate(r.Error.ReadAsString()) : null;
        if (code >= 500 || ex is ResponseDeserializationException) _logger.LogError(ex, "Maxio error {Status}", code);
        else _logger.LogWarning("Maxio refused request: {Status} {Body}", code, raw);

        return code switch
        {
            404 => new SubscriptionException(404, "Not found.", ex),
            422 or 400 => new SubscriptionException(422, "The billing system refused the request.", ex),
            401 or 403 => new SubscriptionException(502, "The billing system is unavailable.", ex),
            429 => new SubscriptionException(503, "The billing system is busy; try again shortly.", ex),
            _ => new SubscriptionException(502, "The billing system returned an unexpected response.", ex),
        };
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
