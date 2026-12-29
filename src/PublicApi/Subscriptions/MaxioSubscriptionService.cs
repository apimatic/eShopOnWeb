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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing on top of Maxio (system of record: nothing is stored locally).
/// Caller identity -> Identity user id = Maxio customer reference.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        Converge converge, IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _users = users;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    private sealed record Caller(string Id, string Email, string UserName);

    // ---------------------------------------------------------------- public operations

    public Task<PlanList> ListPlansAsync() =>
        Run(_settings.ReadBudget, ct => FetchPlansAsync(ct));

    public Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle) =>
        Run(_settings.WriteBudget, async ct =>
        {
            var caller = await ResolveCallerAsync(userName);
            var handle = planHandle?.Trim();
            if (string.IsNullOrEmpty(handle)) handle = _settings.DefaultPlanHandle?.Trim();
            if (string.IsNullOrEmpty(handle))
                throw new SubscriptionException(400, "planHandle is required.");

            var plan = await RequirePlanAsync(handle, ct);
            var customerId = await EnsureCustomerAsync(caller, ct);
            var key = $"{caller.Id}:{plan.Handle}";

            async Task<IReadOnlyList<Subscription>> Mine(CancellationToken c) => await ListSubscriptionsAsync(customerId, c);

            var sub = await _converge.Once<Subscription>("sub:" + key,
                async c => (await Mine(c)).FirstOrDefault(s => s.Product?.Handle == plan.Handle && IsLive(s)),
                async c =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    Reference = key,
                                    // No payment method is captured: bill by invoice (remittance) instead of charging a card.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                }
                            }
                        }, NoRetry, c);
                    return created.Subscription!;
                }, ct);

            _logger.LogInformation("Subscribe: user {UserId} plan {Plan} -> subscription {SubscriptionId} state {State}",
                caller.Id, plan.Handle, sub.Id, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string? userName) =>
        Run(_settings.ReadBudget, async ct =>
        {
            var caller = await ResolveCallerAsync(userName);
            var customerId = await FindCustomerIdAsync(caller.Id, ct);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListOwnedAsync(customerId.Value, ct);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? planHandle) =>
        Run(_settings.WriteBudget, async ct =>
        {
            var caller = await ResolveCallerAsync(userName);
            var handle = planHandle?.Trim();
            if (string.IsNullOrEmpty(handle)) throw new SubscriptionException(400, "planHandle is required.");

            var customerId = await FindCustomerIdAsync(caller.Id, ct)
                ?? throw new SubscriptionException(404, "Subscription not found.");
            var current = await RequireOwnedAsync(customerId, subscriptionId, ct);
            var plan = await RequirePlanAsync(handle, ct);

            if (current.Product?.Handle == plan.Handle && IsLive(current)) return ToDto(current);
            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");

            var result = await _converge.Once<Subscription>($"switch:{subscriptionId}:{plan.Handle}",
                async c => (await ListOwnedAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Handle == plan.Handle && IsLive(s)),
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, NoRetry, c)).Subscription!, ct);

            _logger.LogInformation("Switch: user {UserId} subscription {SubscriptionId} -> plan {Plan}", caller.Id, subscriptionId, plan.Handle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId) =>
        Run(_settings.WriteBudget, async ct =>
        {
            var caller = await ResolveCallerAsync(userName);
            var customerId = await FindCustomerIdAsync(caller.Id, ct)
                ?? throw new SubscriptionException(404, "Subscription not found.");
            var current = await RequireOwnedAsync(customerId, subscriptionId, ct);
            if (current.State == SubscriptionState.Canceled) return ToDto(current);

            var result = await _converge.Once<Subscription>($"cancel:{subscriptionId}",
                async c => (await ListOwnedAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async c => (await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c)).Subscription!, ct);

            _logger.LogInformation("Cancel: user {UserId} subscription {SubscriptionId} state {State}", caller.Id, subscriptionId, result.State?.Value);
            return ToDto(result);
        });

    // ---------------------------------------------------------------- helpers

    private async Task<Caller> ResolveCallerAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new SubscriptionException(401, "Unauthorized.");
        var user = await _users.FindByNameAsync(userName);
        if (user is null) throw new SubscriptionException(401, "Unauthorized.");
        return new Caller(user.Id, user.Email ?? user.UserName ?? userName, user.UserName ?? userName);
    }

    private async Task<PlanList> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null))
            {
                plans.Add(new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name ?? p.Handle!,
                    PriceInCents = p.PriceInCents ?? 0,
                    Price = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PerPage) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return new PlanList(plans, truncated);
    }

    private async Task<PlanDto> RequirePlanAsync(string handle, CancellationToken ct)
    {
        var list = await FetchPlansAsync(ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated) throw new SubscriptionException(503, "The plan list could not be fully read; try again.");
        throw new SubscriptionException(400, $"Plan '{handle}' is not offered.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Reference == reference ? r.Customer.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken ct)
    {
        var existing = await _converge.Once<CustomerBox>("cust:" + caller.Id,
            async c => await FindCustomerIdAsync(caller.Id, c) is { } id ? new CustomerBox(id) : null,
            async c =>
            {
                var local = caller.Email.Split('@')[0];
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = caller.Email,
                            Reference = caller.Id,
                        }
                    }
                }, NoRetry, c);
                return new CustomerBox(r.Customer.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer id."));
            }, ct);
        return existing.Id;
    }

    private sealed record CustomerBox(int Id);

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i.Subscription).Where(s => s is { Id: not null }).Select(s => s!).ToList();
    }

    /// <summary>The customer's subscriptions within the configured product family.</summary>
    private async Task<IReadOnlyList<Subscription>> ListOwnedAsync(int customerId, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct))
            .Where(s => s.Product?.ProductFamily?.Handle is null
                        || s.Product.ProductFamily.Handle == _settings.ProductFamilyHandle)
            .ToList();

    private async Task<Subscription> RequireOwnedAsync(int customerId, int subscriptionId, CancellationToken ct) =>
        (await ListOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId)
        ?? throw new SubscriptionException(404, "Subscription not found.");

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents / 100m,
            State = s.State?.Value,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    // ---------------------------------------------------------------- error boundary

    private async Task<T> Run<T>(TimeSpan budget, Func<CancellationToken, Task<T>> body)
    {
        using var cts = new CancellationTokenSource(budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Translate(ex, cts.IsCancellationRequested);
        }
    }

    private SubscriptionException Translate(Exception ex, bool budgetExpired)
    {
        switch (ex)
        {
            case OperationCanceledException when budgetExpired:
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Billing provider timed out.");
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Billing provider unreachable.");
                return new SubscriptionException(503, "The billing provider is unreachable.", ex);
            case ApiException api:
                var detail = Detail(api);
                _logger.LogWarning(ex, "Billing provider answered {Status}: {Detail}", (int)api.StatusCode, detail);
                var code = (int)api.StatusCode;
                if (code == 422) return new SubscriptionException(422, detail ?? "The billing provider rejected the request.", ex);
                if (code == 404) return new SubscriptionException(404, "Not found.", ex);
                if (code == 429) return new SubscriptionException(503, "Temporarily unavailable.", ex);
                return new SubscriptionException(502, "The billing provider returned an unexpected response.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Billing provider credentials are missing or rejected.");
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure in subscription operation.");
                return new SubscriptionException(500, "Unexpected error.", ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<RawError> e:
                return Truncate(e.Error.ReadAsString());
            default:
                return null;
        }
    }

    private static string? Truncate(string? s) => s is { Length: > 500 } ? s[..500] : s;
}
