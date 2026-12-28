using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (system of record). No local state:
/// the Maxio customer <c>reference</c> is the eShopOnWeb user id, and every repeat is settled
/// against what Maxio holds.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, Converge converge, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _converge = converge;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.CallBudgetSeconds);

    // A read honours the caller hanging up; a write runs on the budget alone so a hang-up
    // never cuts a write Maxio may already be carrying out (its retry then finds the record).
    private CancellationTokenSource ReadScope(CancellationToken aborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private CancellationTokenSource WriteScope() => new(Budget);

    // ---------------------------------------------------------------- plans

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadScope(ct);
        return await ListPlansCoreAsync(cts.Token);
    }

    private async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansCoreAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var current = page;
            var items = await Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = current,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct), "list plans");

            foreach (var p in items.Select(i => i.Product).Where(p => p?.Handle is not null && p.ArchivedAt is null))
            {
                plans.Add(new PlanDto
                {
                    Handle = p!.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PlanPageSize) return (plans, false);
        }
        return (plans, true);
    }

    /// <summary>Cross-operation invariant: a plan handle must be one the product family offers.</summary>
    private async Task ValidatePlanHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, truncated) = await ListPlansCoreAsync(ct);
        if (plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (truncated)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(400, $"'{handle}' is not an available plan.");
    }

    // ---------------------------------------------------------------- identity

    private sealed record Caller(string Reference, string Email);

    private async Task<Caller> ResolveCallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new SubscriptionException(401, "Unauthenticated.");
        var user = await _users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(401, "Unknown user.");
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
        return new Caller(user.Id, email);
    }

    // ---------------------------------------------------------------- customer

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Guard(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct), "find customer");
            // the match carries the key we sent
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (SubscriptionException ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomerAsync(Caller caller, CancellationToken ct) =>
        _converge.Once("cust:" + caller.Reference,
            find: c => FindCustomerAsync(caller.Reference, c),
            write: async c =>
            {
                var local = caller.Email.Split('@')[0];
                var created = await Guard(() => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "eShopOnWeb",
                                Email = caller.Email,
                                Reference = caller.Reference,
                            }
                        }
                    }, cancellationToken: c), "create customer");
                _logger.LogInformation("Maxio customer {CustomerId} created for user {Reference}", created.Customer.Id, caller.Reference);
                return created.Customer;
            }, ct);

    // ---------------------------------------------------------------- subscriptions

    private static bool IsTerminal(SubscriptionState? s) =>
        s is not null && (s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    private static bool IsActive(SubscriptionState? s) =>
        s is not null && (s == SubscriptionState.Active || s == SubscriptionState.Trialing);

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private async Task<IReadOnlyList<MaxioAdvancedBilling.Models.Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Guard(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct), "list subscriptions");
        return list.Select(i => i.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle, CancellationToken requestAborted)
    {
        var caller = await ResolveCallerAsync(principal);
        // Nothing reaches Maxio's write endpoints before the handle is proven to be offered. Reads honour the abort.
        using (var rs = ReadScope(requestAborted))
            await ValidatePlanHandleAsync(planHandle, rs.Token);

        using var cts = WriteScope();
        var ct = cts.Token;
        var customer = await EnsureCustomerAsync(caller, ct);
        var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");

        var sub = await _converge.Once("sub:" + caller.Reference + ":" + planHandle,
            find: async c => (await ListSubscriptionsAsync(customerId, c))
                .FirstOrDefault(s => s.Product?.Handle == planHandle && !IsTerminal(s.State)),
            write: async c =>
            {
                var created = await Guard(() => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = caller.Reference + ":" + planHandle,
                                PaymentCollectionMethod = string.IsNullOrWhiteSpace(_settings.PaymentCollectionMethod)
                                    ? null
                                    : CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod.Trim().ToLowerInvariant(), out var m) ? m : null,
                            }
                        }
                    }, cancellationToken: c), "create subscription");
                _logger.LogInformation("Maxio subscription {SubscriptionId} created on {Plan} for user {Reference}",
                    created.Subscription?.Id, planHandle, caller.Reference);
                return created.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", true);
            }, ct);

        if (sub.Product?.Handle != planHandle || !IsActive(sub.State))
            throw new SubscriptionException(409,
                $"Subscription {sub.Id} to '{planHandle}' exists but is in state '{sub.State?.Value}'.");
        return ToDto(sub);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken requestAborted)
    {
        var caller = await ResolveCallerAsync(principal);
        using var cts = ReadScope(requestAborted);
        var customer = await FindCustomerAsync(caller.Reference, cts.Token);   // read only: never creates
        if (customer?.Id is not { } id) return Array.Empty<SubscriptionDto>();
        var subs = await ListSubscriptionsAsync(id, cts.Token);
        return subs.Where(s => s.Customer?.Reference is null || s.Customer.Reference == caller.Reference)
            .Select(ToDto).ToList();
    }

    /// <summary>Ownership: the subscription's customer reference must be the caller's. Unknown and foreign ids look the same.</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReadOwnedAsync(Caller caller, int id, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (s is null || s.Customer?.Reference is not { } r || r != caller.Reference) return null;
        return s;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await Guard(() => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct), "read subscription");
            return r.Subscription;
        }
        catch (SubscriptionException ex) when (ex.UpstreamStatus == 404)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal principal, int subscriptionId, string? planHandle, CancellationToken requestAborted)
    {
        var caller = await ResolveCallerAsync(principal);
        using (var rs = ReadScope(requestAborted))
        {
            await ValidatePlanHandleAsync(planHandle, rs.Token);
            if (await ReadOwnedAsync(caller, subscriptionId, rs.Token) is null)
                throw new SubscriptionException(404, "Subscription not found.");
        }

        using var cts = WriteScope();
        var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
            find: async c =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, c);
                return s?.Product?.Handle == planHandle && !IsTerminal(s.State) ? s : null;
            },
            write: async c =>
            {
                var r = await Guard(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: c), "switch plan");
                _logger.LogInformation("Maxio subscription {SubscriptionId} moved to {Plan}", subscriptionId, planHandle);
                return r.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", true);
            }, cts.Token);

        if (result.Product?.Handle != planHandle)
            throw new SubscriptionException(502, "Billing did not apply the plan change.", true);
        return ToDto(result);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken requestAborted)
    {
        var caller = await ResolveCallerAsync(principal);
        using (var rs = ReadScope(requestAborted))
        {
            if (await ReadOwnedAsync(caller, subscriptionId, rs.Token) is null)
                throw new SubscriptionException(404, "Subscription not found.");
        }

        using var cts = WriteScope();
        var result = await _converge.Once("cancel:" + subscriptionId,
            find: async c =>
            {
                var s = await ReadSubscriptionAsync(subscriptionId, c);
                return s is not null && s.State == SubscriptionState.Canceled ? s : null;
            },
            write: async c =>
            {
                var r = await Guard(() => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: c), "cancel subscription");
                _logger.LogInformation("Maxio subscription {SubscriptionId} canceled", subscriptionId);
                return r.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.", true);
            }, cts.Token);
        return ToDto(result);
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>The one ladder that turns SDK failures into caller-safe <see cref="SubscriptionException"/>s.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)   // typed A, raw B and ResponseDeserializationException alike
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio {Operation} answered {Status}: {Detail}", what, status, detail);

            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new SubscriptionException(502, "Billing returned a response that could not be processed.", true, status, ex);

            // our credentials / our quota are not the caller's fault
            if (status is 401 or 403) throw new SubscriptionException(502, "Billing is unavailable.", true, status, ex);
            if (status == 429) throw new SubscriptionException(503, "Billing is temporarily unavailable.", true, status, ex);
            if (status is >= 400 and < 500)
                throw new SubscriptionException(status, string.IsNullOrEmpty(detail) ? $"Billing rejected the request ({what})." : detail, true, status, ex);
            throw new SubscriptionException(502, "Billing is unavailable.", true, status, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", what);
            throw new SubscriptionException(504, "Billing did not answer in time.", true, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} connection failure", what);
            throw new SubscriptionException(502, "Billing is unreachable.", true, null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(502, "Billing is unavailable.", true, null, ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            default:
                return null;
        }
    }
}
