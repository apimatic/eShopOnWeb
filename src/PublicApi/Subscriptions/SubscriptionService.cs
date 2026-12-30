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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<ListResult<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<ListResult<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Subscription use-cases on top of Maxio. The eShop user's immutable Id is the Maxio customer reference.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;                          // runaway guard: 5000 rows
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> log)
    {
        _client = client;
        _settings = settings;
        _converge = converge;
        _users = users;
        _log = log;
    }

    // ---------- use-cases ----------

    public Task<ListResult<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Guard(() => ReadBudget(ct), PlansAsync);

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guard(() => WriteBudget(), async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "planHandle is required.");
            var user = await ResolveUser(userName);
            await RequireOfferedPlan(planHandle, token);

            var customerId = await EnsureCustomer(user, token);
            var sub = await _converge.Once("sub:" + user.Id + "/" + planHandle,
                async t => (await ListCustomerSubscriptions(customerId, t)).Items
                    .FirstOrDefault(s => s.Product?.Handle == planHandle && IsLive(s)),
                async t => (await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans do not require a payment method: bill by invoice (remittance) instead of card capture.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, NoRetry, t)).Subscription!,
                token);

            if (sub.State != SubscriptionState.Active)
                throw new SubscriptionException(409, $"Subscription is in state '{sub.State}', not active.");
            _log.LogInformation("Subscribe ok: user {UserId} plan {Plan} subscription {SubscriptionId}", user.Id, planHandle, sub.Id);
            return ToDto(sub);
        });

    public Task<ListResult<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Guard(() => ReadBudget(ct), async token =>
        {
            var user = await ResolveUser(userName);
            var customerId = await FindCustomerId(user.Id, token);
            if (customerId is null) return new ListResult<SubscriptionDto>();
            var subs = await ListCustomerSubscriptions(customerId.Value, token);
            return new ListResult<SubscriptionDto> { Items = subs.Items.Select(ToDto).ToList(), IsComplete = subs.IsComplete };
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(() => WriteBudget(), async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "planHandle is required.");
            var user = await ResolveUser(userName);
            await RequireOfferedPlan(planHandle, token);
            await RequireOwned(user, subscriptionId, token);

            var sub = await _converge.Once("switch:" + subscriptionId + "/" + planHandle,
                async t =>
                {
                    var s = await ReadSubscription(subscriptionId, t);
                    return s.Product?.Handle == planHandle ? s : null;
                },
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, NoRetry, t)).Subscription!,
                token);
            _log.LogInformation("Switch ok: user {UserId} subscription {SubscriptionId} -> {Plan}", user.Id, subscriptionId, planHandle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard(() => WriteBudget(), async token =>
        {
            var user = await ResolveUser(userName);
            await RequireOwned(user, subscriptionId, token);

            var sub = await _converge.Once("cancel:" + subscriptionId,
                async t =>
                {
                    var s = await ReadSubscription(subscriptionId, t);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async t => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, t)).Subscription!,
                token);
            _log.LogInformation("Cancel ok: user {UserId} subscription {SubscriptionId}", user.Id, subscriptionId);
            return ToDto(sub);
        });

    // ---------- Maxio helpers ----------

    private async Task<ListResult<SubscriptionPlanDto>> PlansAsync(CancellationToken ct)
    {
        var result = new ListResult<SubscriptionPlanDto> { IsComplete = false };
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                result.Items.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (batch.Count < PerPage) { result.IsComplete = true; break; }
        }
        return result;
    }

    private async Task RequireOfferedPlan(string handle, CancellationToken ct)
    {
        var plans = await PlansAsync(ct);
        if (plans.Items.Any(p => p.Handle == handle)) return;
        if (!plans.IsComplete) throw new SubscriptionException(503, "Plan catalog is temporarily unavailable.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
    }

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var c = (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            return c.Reference == reference ? c.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _converge.Once("cust:" + user.Id,
            async t => await FindCustomerId(user.Id, t) is { } id ? new CustomerRef(id) : null,
            async t =>
            {
                var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
                var local = email.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Customer",
                            Email = email,
                            Reference = user.Id,
                        },
                    },
                }, NoRetry, t);
                return new CustomerRef(created.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer id."));
            }, ct);
        return customer.Id;
    }

    private sealed record CustomerRef(int Id);

    private async Task<ListResult<Subscription>> ListCustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var result = new ListResult<Subscription> { IsComplete = false };
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct);
            result.Items.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PerPage) { result.IsComplete = true; break; }
        }
        return result;
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");

    private async Task RequireOwned(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(user.Id, ct);
        if (customerId is null) throw new SubscriptionException(404, "Subscription not found.");
        var subs = await ListCustomerSubscriptions(customerId.Value, ct);
        if (subs.Items.Any(s => s.Id == subscriptionId)) return;
        if (!subs.IsComplete) throw new SubscriptionException(503, "Subscriptions are temporarily unavailable.");
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt,
    };

    private async Task<ApplicationUser> ResolveUser(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    // ---------- budget and error boundary ----------

    // A read follows the caller's cancellation; a write runs on the budget alone so a hang-up never cuts it.
    private (CancellationTokenSource Cts, CancellationToken Token) ReadBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return (cts, cts.Token);
    }

    private (CancellationTokenSource Cts, CancellationToken Token) WriteBudget()
    {
        var cts = new CancellationTokenSource(Budget);
        return (cts, cts.Token);
    }

    // Provider validation messages (no request data) for the typed 422 bodies we know.
    private static string ProviderErrors(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m1)) errors = m1.Errors;
        else if (ex is ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> b && b.Error.TryGetErrorListResponseModel(out var m2)) errors = m2.Errors;
        var text = errors is null ? "" : string.Join("; ", errors);
        return text.Length > 500 ? text[..500] : text;
    }

    private async Task<T> Guard<T>(Func<(CancellationTokenSource Cts, CancellationToken Token)> budget, Func<CancellationToken, Task<T>> action)
    {
        var (cts, token) = budget();
        using (cts)
        {
            try
            {
                return await action(token);
            }
            catch (SubscriptionException) { throw; }
            catch (ApiException ex)   // typed, raw and ResponseDeserializationException alike
            {
                var status = (int)ex.StatusCode;
                _log.LogWarning(ex, "Maxio answered {Status} on {Method} {Uri}", status, ex.Method, ex.RequestUri?.AbsolutePath);
                var isRead2xx = status is >= 200 and < 300;
                if (status == 422)
                {
                    var detail = ProviderErrors(ex);
                    _log.LogWarning("Maxio 422 detail: {Detail}", detail);
                    throw new SubscriptionException(422, "The billing provider rejected the request" + (detail.Length > 0 ? ": " + detail : "."), ex);
                }
                if (status == 404) throw new SubscriptionException(404, "Not found at the billing provider.", ex);
                if (status == 429) throw new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex);
                throw new SubscriptionException(502, isRead2xx ? "Billing provider returned an unreadable response." : "Billing provider error.", ex);
            }
            catch (SdkTimeoutException ex)
            {
                _log.LogError(ex, "Maxio call timed out");
                throw new SubscriptionException(504, "Billing provider did not answer in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _log.LogError(ex, "Maxio unreachable");
                throw new SubscriptionException(502, "Billing provider unreachable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _log.LogError(ex, "Maxio credentials missing or rejected");
                throw new SubscriptionException(502, "Billing provider unavailable.", ex);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new SubscriptionException(504, "The operation timed out.");
            }
        }
    }
}
