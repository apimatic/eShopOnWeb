using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Fronts the Maxio SDK. Maxio is the system of record: nothing is stored locally.
/// </summary>
public sealed class SubscriptionBilling : ISubscriptionBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    // Writes are never resent by the SDK; Converge owns every repeat.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly string _family;
    private readonly ILogger<SubscriptionBilling> _log;

    public SubscriptionBilling(MaxioAdvancedBillingClient client, Converge converge,
        UserManager<ApplicationUser> users, IOptions<MaxioSettings> settings, ILogger<SubscriptionBilling> log)
    {
        _client = client;
        _converge = converge;
        _users = users;
        _family = settings.Value.ProductFamilyHandle!.Trim();
        _log = log;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Guard(true, ct, async token =>
        {
            var (plans, truncated) = await ReadPlans(token);
            return new PlanList(plans.Select(ToPlan).ToList(), truncated);
        });

    public Task<SubscriptionList> ListMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken ct) =>
        Guard(true, ct, async token =>
        {
            var who = await Identify(user);
            var customer = await FindCustomer(who.CustomerRef, token);
            if (customer?.Id is not int customerId)
                return new SubscriptionList(Array.Empty<SubscriptionDto>(), false);
            var (subs, truncated) = await ReadSubscriptions(customerId, token);
            return new SubscriptionList(subs.Where(InFamily).OrderBy(s => s.Id).Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var plan = await RequirePlan(planHandle, token);
            var who = await Identify(user);
            var customer = await EnsureCustomer(who, token);
            var customerId = customer.Id!.Value;

            var sub = await _converge.Once($"sub:{who.Key}:{plan}",
                find: async c => (await ReadAllSubscriptions(customerId, c))
                    .FirstOrDefault(s => InFamily(s) && IsLive(s) && s.Product?.Handle == plan),
                write: async c =>
                {
                    var existing = await ReadAllSubscriptions(customerId, c);
                    var prefix = $"{who.CustomerRef}:{plan}:";
                    var n = 1 + existing.Count(s => s.Reference != null && s.Reference.StartsWith(prefix, StringComparison.Ordinal));
                    SubscriptionResponse created;
                    try
                    {
                        created = await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = plan,
                                        CustomerId = customerId,
                                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                                        Reference = prefix + n
                                    }
                                }
                            }, NoRetry, c);
                    }
                    catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
                    {
                        if (ex.Error.TryGetErrorListResponseModel(out var list))
                            _log.LogWarning("Maxio refused subscription create: {Errors}", string.Join("; ", list.Errors));
                        throw;
                    }
                    return created.Subscription ?? throw new BillingException(BillingFailure.Unavailable,
                        "Billing provider returned an empty subscription.");
                }, token);

            _log.LogInformation("Subscribe ok: user {UserKey} plan {Plan} subscription {SubscriptionId}", who.Key, plan, sub.Id);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var who = await Identify(user);
            var owned = await RequireOwned(who, subscriptionId, token);
            var target = await RequirePlan(planHandle, token);
            if (!IsLive(owned))
                throw new BillingException(BillingFailure.Conflict, "Only an active subscription can be switched to another plan.");

            var sub = await _converge.Once($"switch:{subscriptionId}:{target}",
                find: async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return current != null && IsLive(current) && current.Product?.Handle == target ? current : null;
                },
                write: async c =>
                {
                    SubscriptionResponse r;
                    try
                    {
                        r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = target }
                                }
                            }, NoRetry, c);
                    }
                    catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
                    {
                        if (ex.Error.TryGetErrorListResponseModel(out var list))
                            _log.LogWarning("Maxio refused plan switch: {Errors}", string.Join("; ", list.Errors));
                        throw;
                    }
                    return r.Subscription ?? throw new BillingException(BillingFailure.Unavailable,
                        "Billing provider returned an empty subscription.");
                }, token);

            _log.LogInformation("Switch ok: subscription {SubscriptionId} now on {Plan}", sub.Id, target);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct) =>
        Guard(false, ct, async token =>
        {
            var who = await Identify(user);
            await RequireOwned(who, subscriptionId, token);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                find: async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return current != null && current.State == SubscriptionState.Canceled ? current : null;
                },
                write: async c =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c);
                    return r.Subscription ?? throw new BillingException(BillingFailure.Unavailable,
                        "Billing provider returned an empty subscription.");
                }, token);

            _log.LogInformation("Cancel ok: subscription {SubscriptionId}", sub.Id);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- identity & customer

    private sealed record Who(string Key, string CustomerRef, string Email, string UserName);

    private async Task<Who> Identify(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(BillingFailure.NotFound, "Unknown user.");
        var user = await _users.FindByNameAsync(name);
        if (user == null)
            throw new BillingException(BillingFailure.NotFound, "Unknown user.");
        var email = user.Email ?? user.UserName ?? name;
        return new Who(user.Id, "eshop-user-" + user.Id, email, name);
    }

    private async Task<Customer?> FindCustomer(string customerRef, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerRef }, cancellationToken: ct);
            return r.Customer.Reference == customerRef && r.Customer.Id != null ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(Who who, CancellationToken ct) =>
        _converge.Once($"cust:{who.Key}",
            find: c => FindCustomer(who.CustomerRef, c),
            write: async c =>
            {
                var local = who.Email.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "eShopOnWeb",
                            Email = who.Email,
                            Reference = who.CustomerRef
                        }
                    }
                }, NoRetry, c);
                if (created.Customer.Id == null)
                    throw new BillingException(BillingFailure.Unavailable, "Billing provider returned an empty customer.");
                return created.Customer;
            }, ct);

    // ---------------------------------------------------------------- plans & subscriptions

    private static async Task<(List<T> Items, bool Truncated)> Pages<T>(Func<int, Task<IReadOnlyList<T>>> fetch)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await fetch(page);
            all.AddRange(items);
            if (items.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<(List<Product> Plans, bool Truncated)> ReadPlans(CancellationToken ct)
    {
        var (rows, truncated) = await Pages(async page => await _client.ProductFamilies.ListProductsForProductFamily(
            new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _family,
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct));
        return (rows.Select(r => r.Product).Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt == null).ToList(), truncated);
    }

    /// <summary>Validates a handle against the plans the family offers (never trusts the caller's value).</summary>
    private async Task<string> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(BillingFailure.BadRequest, "A plan handle is required.");
        var (plans, truncated) = await ReadPlans(ct);
        var match = plans.FirstOrDefault(p => p.Handle == handle.Trim());
        if (match != null) return match.Handle!;
        if (truncated)
            throw new BillingException(BillingFailure.Unavailable, "The plan list could not be fully read; try again later.");
        throw new BillingException(BillingFailure.BadRequest, $"'{handle}' is not an available plan.");
    }

    private async Task<(List<Subscription> Items, bool Truncated)> ReadSubscriptions(int customerId, CancellationToken ct)
    {
        var all = new Dictionary<int, Subscription>();
        var truncated = false;
        foreach (var state in new SubscriptionStateFilter?[] { null, SubscriptionStateFilter.Canceled })
        {
            var (rows, t) = await Pages(async page => await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, State = state, Page = page, PerPage = PerPage },
                cancellationToken: ct));
            truncated |= t;
            foreach (var r in rows)
                if (r.Subscription?.Id is int id) all[id] = r.Subscription;
        }
        return (all.Values.ToList(), truncated);
    }

    /// <summary>Complete read, or a failure: used where a partial list could cause a wrong write.</summary>
    private async Task<List<Subscription>> ReadAllSubscriptions(int customerId, CancellationToken ct)
    {
        var (items, truncated) = await ReadSubscriptions(customerId, ct);
        if (truncated)
            throw new BillingException(BillingFailure.Unavailable, "The subscription list could not be fully read; try again later.");
        return items;
    }

    private async Task<Subscription?> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>The subscription must belong to the caller's customer and the configured family; otherwise 404.</summary>
    private async Task<Subscription> RequireOwned(Who who, int id, CancellationToken ct)
    {
        var notFound = new BillingException(BillingFailure.NotFound, "Subscription not found.");
        var customer = await FindCustomer(who.CustomerRef, ct) ?? throw notFound;
        var sub = await ReadSubscription(id, ct);
        if (sub == null || sub.Customer?.Id != customer.Id || !InFamily(sub)) throw notFound;
        return sub;
    }

    private bool InFamily(Subscription s) => s.Product?.ProductFamily?.Handle == _family;

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.ProductPriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? 0) / 100m,
        State = s.State?.Value ?? "",
        IsActive = IsLive(s),
        NextBillingDate = IsLive(s) ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
        Reference = s.Reference
    };

    // ---------------------------------------------------------------- boundary: one budget, one ladder

    /// <summary>
    /// Bounds the whole handler to <see cref="Budget"/> (reads also stop when the caller hangs up;
    /// a write runs on the budget alone so a hang-up never cuts a write the provider may be carrying out)
    /// and converts every SDK failure to <see cref="BillingException"/>.
    /// </summary>
    private async Task<T> Guard<T>(bool isRead, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogWarning("Billing provider answered {Status} ({Kind}): {Message}", status, ex.GetType().Name, ex.Message);
            if (ex is ResponseDeserializationException || status is 401 or 403 or 429 or >= 500)
                throw new BillingException(BillingFailure.Unavailable, "The billing provider is unavailable.", ex);
            if (status == 404)
                throw new BillingException(BillingFailure.NotFound, "Not found at the billing provider.", ex);
            if (status == 422 || status == 400)
                throw new BillingException(BillingFailure.BadRequest, "The billing provider rejected the request.", ex);
            throw new BillingException(BillingFailure.Unavailable, "The billing provider is unavailable.", ex);
        }
        catch (SdkException ex) when (ex is SdkConnectionException or AuthSchemeException)
        {
            _log.LogError(ex, "Billing provider not reachable or credentials unusable");
            throw new BillingException(BillingFailure.Unavailable, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.LogError("Billing call exceeded its {Budget}s budget", Budget.TotalSeconds);
            throw new BillingException(BillingFailure.Unavailable, "The billing provider did not answer in time.");
        }
    }
}
