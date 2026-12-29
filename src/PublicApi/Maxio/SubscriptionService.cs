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
/// The single boundary in front of the Maxio SDK: bounds every call, serialises repeats per key
/// (Converge), keeps the provider as the only record, and translates SDK failures.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int PlanMaxPages = 10;

    // Maxio may queue more than 4 concurrent calls per site; stay under that.
    private readonly SemaphoreSlim _limiter = new(4, 4);
    private readonly Converge _converge = new();
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly string _familyId;
    private readonly TimeSpan _budget;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger, TimeSpan? budget = null)
    {
        _client = client;
        _logger = logger;
        _familyId = "handle:" + settings.Value.ProductFamilyHandle;
        _budget = budget ?? TimeSpan.FromSeconds(30);
    }

    // ---- plans -------------------------------------------------------------------------------

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Run(ct, c => ReadPlansAsync(c.Read));

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= PlanMaxPages; page++)
        {
            var items = await Limited(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = _familyId,
                    Page = page,
                    PerPage = PlanPageSize
                }, cancellationToken: ct), ct);

            foreach (var p in items.Select(i => i.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize) return new PlanList(plans, false);
        }
        return new PlanList(plans, true);
    }

    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var list = await ReadPlansAsync(ct);
        if (list.Plans.Any(p => p.Handle == planHandle)) return;
        if (list.IsPartial)
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The plan catalog could not be read completely.");
        throw new SubscriptionException(HttpStatusCode.UnprocessableEntity, "Unknown plan handle.");
    }

    // ---- subscribe ---------------------------------------------------------------------------

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(MaxioUser user, string planHandle, CancellationToken ct) =>
        Run(ct, async c =>
        {
            var read = c.Read;
            var write = c.Write;
            await EnsureOfferedAsync(planHandle, read);
            var customer = await EnsureCustomerAsync(user, read, write);
            var created = false;
            var sub = await _converge.Once($"subscribe:{user.Reference}:{planHandle}",
                async t => (await ListCustomerSubscriptionsAsync(customer.Id!.Value, t))
                    .FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s)),
                async t =>
                {
                    created = true;
                    try
                    {
                        var r = await Limited(() => _client.Subscriptions.CreateSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = planHandle,
                                        CustomerId = customer.Id,
                                        // No card capture in this app: the shopper is billed by invoice (remittance).
                                        PaymentCollectionMethod = CollectionMethod.Remittance
                                    }
                                }
                            }, NoRetry, t), t);
                        return r.Subscription!;
                    }
                    catch (ApiException<CreateSubscriptionError> ex)
                    {
                        c.Detail = Describe(ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
                        throw;
                    }
                }, read, write);
            _logger.LogInformation("Subscribe user {UserId} plan {Plan} -> subscription {SubscriptionId} ({Path})",
                user.Reference, planHandle, sub.Id, created ? "written" : "found");
            return (ToDto(sub), created);
        });

    private async Task<Customer> EnsureCustomerAsync(MaxioUser user, CancellationToken read, CancellationToken write) =>
        await _converge.Once($"customer:{user.Reference}",
            t => FindCustomerAsync(user.Reference, t),
            async t =>
            {
                    var r = await Limited(() => _client.Customers.CreateCustomer(
                        new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = user.FirstName,
                                    LastName = user.LastName,
                                    Email = user.Email,
                                    Reference = user.Reference
                                }
                            }
                        }, NoRetry, t), t);
                    return r.Customer!;
            }, read, write);

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Limited(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct), ct);
            return r.Customer is { Reference: { } rf } c && rf == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var r = await Limited(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct), ct);
        return r.Select(x => x.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    // ---- read --------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(MaxioUser user, CancellationToken ct) =>
        Run(ct, async c =>
        {
            var read = c.Read;
            var customer = await FindCustomerAsync(user.Reference, read);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var family = _familyId["handle:".Length..];
            var subs = await ListCustomerSubscriptionsAsync(customer.Id.Value, read);
            return subs.Where(s => s.Product?.ProductFamily?.Handle == family).Select(ToDto).ToList();
        });

    // ---- switch ------------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchPlanAsync(MaxioUser user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(ct, async c =>
        {
            var read = c.Read;
            var write = c.Write;
            await EnsureOfferedAsync(planHandle, read);
            await EnsureOwnedAsync(user, subscriptionId, read);
            var sub = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s.Product?.Handle == planHandle && IsLive(s) ? s : null;
                },
                async t =>
                {
                    try
                    {
                        var r = await Limited(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                                }
                            }, NoRetry, t), t);
                        return r.Subscription!;
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex)
                    {
                        c.Detail = Describe(ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
                        throw;
                    }
                }, read, write);
            _logger.LogInformation("Switch user {UserId} subscription {SubscriptionId} -> plan {Plan}",
                user.Reference, subscriptionId, planHandle);
            return ToDto(sub);
        });

    // ---- cancel ------------------------------------------------------------------------------

    public Task<SubscriptionDto> CancelAsync(MaxioUser user, int subscriptionId, CancellationToken ct) =>
        Run(ct, async c =>
        {
            var read = c.Read;
            var write = c.Write;
            await EnsureOwnedAsync(user, subscriptionId, read);
            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async t =>
                {
                        var r = await Limited(() => _client.SubscriptionStatus.CancelSubscription(
                            new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                            {
                                SubscriptionId = subscriptionId
                            }, cancellationToken: t), t);
                        return r.Subscription!;
                }, read, write);
            _logger.LogInformation("Cancel user {UserId} subscription {SubscriptionId}", user.Reference, subscriptionId);
            return ToDto(sub);
        });

    private async Task EnsureOwnedAsync(MaxioUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(user.Reference, ct);
        var owned = customer?.Id is { } id
                    && (await ListCustomerSubscriptionsAsync(id, ct)).Any(s => s.Id == subscriptionId);
        if (!owned) throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var r = await Limited(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct), ct);
        return r.Subscription ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned an empty subscription.");
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle,
            s.Product?.Name,
            cents,
            cents / 100m,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    private async Task<T> Limited<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _limiter.WaitAsync(ct);
        try { return await call(); }
        finally { _limiter.Release(); }
    }

    private sealed class Ctx
    {
        public CancellationToken Read { get; init; }
        public CancellationToken Write { get; init; }
        /// <summary>Provider-supplied validation detail captured by a write's typed catch.</summary>
        public string? Detail { get; set; }
    }

    private static string? Describe(IEnumerable<string>? messages) => messages is null ? null : string.Join("; ", messages);
    private static string? Describe(string? message) => message;

    /// <summary>One deadline for the whole operation; reads also stop when the caller goes away,
    /// writes do not (a hang-up must not cut a write the provider may be carrying out).</summary>
    private async Task<T> Run<T>(CancellationToken caller, Func<Ctx, Task<T>> body)
    {
        using var budget = new CancellationTokenSource(_budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, caller);
        var c = new Ctx { Read = linked.Token, Write = budget.Token };
        try
        {
            return await body(c);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.");
        }
        catch (SubscriptionException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Billing provider returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is 401 or 403)
            {
                _logger.LogError("Billing provider refused our credentials (HTTP {Status})", status);
                throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
            }
            if (status == 429)
                throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing provider is busy, try again shortly.", ex);
            if (status == 404)
                throw new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex);
            if (status is >= 400 and < 500)
            {
                var detail = c.Detail;
                _logger.LogWarning("Billing provider rejected the request (HTTP {Status}): {Detail}", status, detail);
                throw new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                    string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex);
            }
            _logger.LogError(ex, "Billing provider error (HTTP {Status})", status);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Billing provider timed out");
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Billing provider unreachable");
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials missing or not applicable");
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
        }
    }
}
