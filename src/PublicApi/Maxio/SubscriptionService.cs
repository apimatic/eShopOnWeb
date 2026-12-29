using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId);
}

/// <summary>The single place that talks to Maxio. Maxio is the system of record; nothing is stored locally.</summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> log)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _users = users;
        _log = log;
    }

    // ---- identity -------------------------------------------------------------------------------------------

    private static string ReferenceFor(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(401, "Unauthenticated.");
        return userName.Trim().ToLowerInvariant();
    }

    // ---- budget / error translation -----------------------------------------------------------------------

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken callerAbort = default)
    {
        // Reads link the caller's abort token; writes pass default so a hang-up never cuts a write mid-flight.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerAbort);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or could not be applied.");
            throw new SubscriptionException(500, "Billing provider is misconfigured.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio call timed out; outcome of any write is settled by the caller retrying.");
            throw new SubscriptionException(504, "The billing provider did not answer in time. Please retry.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable.");
            throw new SubscriptionException(502, "The billing provider is unreachable. Please retry.", ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError(ex, "Maxio call failed with HTTP {Status} ({Type}).", status, ex.GetType().Name);
            throw status switch
            {
                401 or 403 => new SubscriptionException(500, "Billing provider is misconfigured.", ex),
                429 => new SubscriptionException(503, "The billing provider is busy. Please retry shortly.", ex),
                422 => new SubscriptionException(422, "The billing provider rejected the request.", ex),
                _ => new SubscriptionException(502, "The billing provider returned an unexpected response.", ex),
            };
        }
    }

    private static string Join(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : "rejected";

    // ---- catalog (legal plan-handle set) ------------------------------------------------------------------

    public Task<PlanCatalog> GetPlansAsync(CancellationToken ct) => Run(c => LoadCatalog(c), ct);

    private async Task<PlanCatalog> LoadCatalog(CancellationToken ct)
    {
        const int perPage = 200;
        var plans = new List<PlanDto>();
        var truncated = false;
        try
        {
            for (var page = 1; ; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = perPage,
                    }, cancellationToken: ct);

                foreach (var item in items)
                {
                    var p = item.Product;
                    if (p?.Handle is null || p.ArchivedAt is not null) continue;
                    plans.Add(new PlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name ?? p.Handle,
                        PriceInCents = p.PriceInCents ?? 0,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit?.Value,
                    });
                }

                if (items.Count < perPage) break;
                if (page >= _settings.MaxCatalogPages) { truncated = true; break; }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _log.LogError("Configured Maxio:ProductFamilyHandle does not resolve to a product family.");
            throw new SubscriptionException(503, "Subscription catalog is not available.", ex);
        }
        return new PlanCatalog(plans, truncated);
    }

    private async Task<PlanDto> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var catalog = await LoadCatalog(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (catalog.Truncated) throw new SubscriptionException(503, "Plan catalog could not be fully read. Please retry.");
        throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
    }

    // ---- customer -------------------------------------------------------------------------------------------

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = r.Customer;
            return c is not null && string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomer(string userName, string reference, CancellationToken ct)
    {
        return await _converge.Once("customer:" + reference,
            c => FindCustomer(reference, c),
            async c =>
            {
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email))
                    email = userName.Contains('@') ? userName : $"{Uri.EscapeDataString(reference)}@eshop.invalid";
                var first = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
                if (string.IsNullOrWhiteSpace(first)) first = "Shopper";
                var created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = "Customer",
                                Email = email,
                                Reference = reference,
                            }
                        }
                    }, NoRetry, c);
                return created.Customer ?? throw new SubscriptionException(502, "The billing provider returned an unexpected response.");
            }, ct);
    }

    // ---- subscriptions --------------------------------------------------------------------------------------

    private static readonly SubscriptionState[] DeadStates =
        { SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.TrialEnded };

    private static bool IsLive(Subscription s) => s.State is not null && !DeadStates.Any(d => s.State == d);

    private bool InFamily(Subscription s) =>
        s.Product?.ProductFamily?.Handle is { } h &&
        string.Equals(h, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        State = s.State?.Value ?? "",
        NextBillingDate = s.State == SubscriptionState.Canceled ? null : s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };

    private async Task<List<Subscription>> ListFamilySubscriptions(int customerId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all.Select(r => r.Subscription).OfType<Subscription>().Where(InFamily).ToList();
    }

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle) => Run(async ct =>
    {
        var reference = ReferenceFor(userName);
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle;
        var plan = await RequirePlan(handle, ct);
        var customer = await EnsureCustomer(userName, reference, ct);
        var customerId = customer.Id ?? throw new SubscriptionException(502, "The billing provider returned an unexpected response.");

        MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var collectionMethod);
        var key = $"subscription:{reference}:{plan.Handle}";
        var sub = await _converge.Once(key,
            async c => (await ListFamilySubscriptions(customerId, c))
                .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal)),
            async c =>
            {
                try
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
                                    PaymentCollectionMethod = collectionMethod,
                                }
                            }
                        }, NoRetry, c);
                    return r.Subscription ?? throw new SubscriptionException(502, "The billing provider returned an unexpected response.");
                }
                catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    var msg = ex.Error.TryGetErrorListResponseModel(out var list) ? Join(list.Errors) : "rejected";
                    _log.LogWarning("Maxio refused subscribe for plan {Plan}: {Errors}", plan.Handle, msg);
                    throw new SubscriptionException(422, "Subscription was rejected: " + msg, ex);
                }
            }, ct);

        _log.LogInformation("Subscribe: user {User} plan {Plan} -> subscription {Id} state {State}", reference, plan.Handle, sub.Id, sub.State?.Value);
        return ToDto(sub);
    });

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken ct) => Run<IReadOnlyList<SubscriptionDto>>(async c =>
    {
        var reference = ReferenceFor(userName);
        var customer = await FindCustomer(reference, c);
        if (customer?.Id is not { } id) return Array.Empty<SubscriptionDto>();
        var subs = await ListFamilySubscriptions(id, c);
        return subs.Select(ToDto).ToList();
    }, ct);

    /// <summary>Reads the subscription and proves it belongs to the caller and to the configured family.</summary>
    private async Task<Subscription> ReadOwned(string reference, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub = null;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }

        var owned = sub is not null && InFamily(sub);
        if (owned)
        {
            var custRef = sub!.Customer?.Reference;
            if (custRef is not null)
                owned = string.Equals(custRef, reference, StringComparison.Ordinal);
            else
            {
                var mine = await FindCustomer(reference, ct);
                owned = mine?.Id is not null && mine.Id == sub.Customer?.Id;
            }
        }
        if (!owned) throw new SubscriptionException(404, "Subscription not found.");
        return sub!;
    }

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle) => Run(async ct =>
    {
        var reference = ReferenceFor(userName);
        var plan = await RequirePlan(planHandle, ct);
        var current = await ReadOwned(reference, subscriptionId, ct);
        if (!IsLive(current)) throw new SubscriptionException(409, "Subscription is not active.");

        var sub = await _converge.Once($"switch:{subscriptionId}:{plan.Handle}",
            async c =>
            {
                var s = await ReadOwned(reference, subscriptionId, c);
                return string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) ? s : null;
            },
            async c =>
            {
                try
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, NoRetry, c);
                    return r.Subscription ?? throw new SubscriptionException(502, "The billing provider returned an unexpected response.");
                }
                catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    var msg = ex.Error.TryGetErrorListResponseModel(out var list) ? Join(list.Errors) : "rejected";
                    _log.LogWarning("Maxio refused switch of {Id} to {Plan}: {Errors}", subscriptionId, plan.Handle, msg);
                    throw new SubscriptionException(422, "Plan switch was rejected: " + msg, ex);
                }
            }, ct);

        _log.LogInformation("Switch: user {User} subscription {Id} -> plan {Plan}", reference, subscriptionId, plan.Handle);
        return ToDto(sub);
    });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId) => Run(async ct =>
    {
        var reference = ReferenceFor(userName);
        await ReadOwned(reference, subscriptionId, ct);

        var sub = await _converge.Once($"cancel:{subscriptionId}",
            async c =>
            {
                var s = await ReadOwned(reference, subscriptionId, c);
                return s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? s : null;
            },
            async c =>
            {
                try
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c);
                    return r.Subscription ?? throw new SubscriptionException(502, "The billing provider returned an unexpected response.");
                }
                catch (ApiException<CancelSubscriptionError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    _log.LogWarning("Maxio refused cancel of {Id}.", subscriptionId);
                    throw new SubscriptionException(422, "Cancellation was rejected by the billing provider.", ex);
                }
            }, ct);

        _log.LogInformation("Cancel: user {User} subscription {Id} state {State}", reference, subscriptionId, sub.State?.Value);
        return ToDto(sub);
    });
}
