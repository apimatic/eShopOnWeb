using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (the system of record: nothing is stored locally).
/// The Maxio customer is identified by its <c>reference</c>, derived from the eShop user name.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const string LastNamePlaceholder = "eShop Customer";

    /// <summary>Total budget of one service call (all Maxio calls inside it).</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);

    /// <summary>Every write passes this: the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    private readonly record struct Calls(CancellationToken Read, CancellationToken Write);

    // ---------------------------------------------------------------- plans

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Run(ct, calls => ReadPlansAsync(calls.Read));

    /// <summary>Plans = non-archived products of the configured product family. Paged, with a cap.</summary>
    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var result = new PlanListResult();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await ProviderFailure.Guard(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                },
                cancellationToken: ct));

            foreach (var item in products)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null || string.IsNullOrWhiteSpace(p.Handle))
                    continue;
                result.Plans.Add(new PlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (products.Count < PlansPerPage)
                return result;
        }

        result.IsComplete = false;
        return result;
    }

    /// <summary>Invariant: a plan handle a caller supplies must be one the product family really returns.</summary>
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");

        var plans = await ReadPlansAsync(ct);
        if (plans.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            return;
        if (!plans.IsComplete)
            throw new SubscriptionException(502, "The plan catalog could not be read completely; please retry.");

        throw new SubscriptionException(400,
            $"Unknown plan '{planHandle}'. Available plans: {string.Join(", ", plans.Plans.Select(p => p.Handle))}.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        var key = UserKey(userName);
        return Run(ct, calls => _turns.Take("user:" + key, async () =>
        {
            await EnsureOfferedPlanAsync(planHandle, calls.Read);
            var customerId = await EnsureCustomerAsync(key, calls);

            // A repeat: the user's customer already holds a live subscription to this plan.
            var existing = FindLive(await ListSubscriptionsAsync(customerId, calls.Read), planHandle);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: customer {CustomerId} already holds subscription {SubscriptionId} on {Plan}",
                    customerId, existing.Id, planHandle);
                return (ToDto(existing), false);
            }

            Subscription created;
            try
            {
                var response = await ProviderFailure.Guard(() => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // No card is captured at signup: invoice-based (remittance) collection.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: calls.Write));
                created = response.Subscription
                    ?? throw new ProviderFailure(FailureKind.Unreadable, HttpStatusCode.OK, "no subscription in response", new InvalidOperationException());
            }
            catch (ProviderFailure f) when (f.OutcomeUnknown && !calls.Write.IsCancellationRequested)
            {
                // Did it land? Read once more; a match is the success, otherwise the outcome is unknown.
                var found = FindLive(await ListSubscriptionsAsync(customerId, calls.Read), planHandle);
                if (found is null) throw;
                created = found;
            }

            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan}: subscription {SubscriptionId}",
                customerId, planHandle, created.Id);
            return (ToDto(created), true);
        }, calls.Read));
    }

    // ------------------------------------------------------ my subscriptions

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionDto>>(ct, async calls =>
        {
            var customerId = await FindCustomerIdAsync(UserKey(userName), calls.Read);
            if (customerId is null)
                return Array.Empty<SubscriptionDto>();
            return (await ListSubscriptionsAsync(customerId.Value, calls.Read)).Select(ToDto).ToList();
        });

    // --------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        var key = UserKey(userName);
        return Run(ct, calls => _turns.Take("sub:" + subscriptionId, async () =>
        {
            await EnsureOfferedPlanAsync(planHandle, calls.Read);
            var current = await FindOwnedSubscriptionAsync(key, subscriptionId, calls.Read);

            // A repeat: the subscription is already live on the target plan.
            if (IsOn(current, planHandle) && IsActive(current))
                return ToDto(current);

            Subscription switched;
            try
            {
                var response = await ProviderFailure.Guard(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: calls.Write));
                switched = response.Subscription
                    ?? throw new ProviderFailure(FailureKind.Unreadable, HttpStatusCode.OK, "no subscription in response", new InvalidOperationException());
            }
            catch (ProviderFailure f) when (f.OutcomeUnknown && !calls.Write.IsCancellationRequested)
            {
                var now = await ReadSubscriptionAsync(subscriptionId, calls.Read);
                if (!(IsOn(now, planHandle) && IsActive(now))) throw;
                switched = now;
            }

            _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}", subscriptionId, planHandle);
            return ToDto(switched);
        }, calls.Read));
    }

    // --------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var key = UserKey(userName);
        return Run(ct, calls => _turns.Take("sub:" + subscriptionId, async () =>
        {
            var current = await FindOwnedSubscriptionAsync(key, subscriptionId, calls.Read);

            // A repeat: already canceled.
            if (IsCanceled(current))
                return ToDto(current);

            Subscription canceled;
            try
            {
                var response = await ProviderFailure.Guard(() => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    },
                    requestOptions: SendOnce,
                    cancellationToken: calls.Write));
                canceled = response.Subscription
                    ?? throw new ProviderFailure(FailureKind.Unreadable, HttpStatusCode.OK, "no subscription in response", new InvalidOperationException());
            }
            catch (ProviderFailure f) when (!calls.Write.IsCancellationRequested
                && (f.OutcomeUnknown || (f.Kind == FailureKind.Refused && f.Status == HttpStatusCode.UnprocessableEntity)))
            {
                // Dropped call, or "already canceled" (422): the live record decides.
                var now = await ReadSubscriptionAsync(subscriptionId, calls.Read);
                if (!IsCanceled(now)) throw;
                canceled = now;
            }

            _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
            return ToDto(canceled);
        }, calls.Read));
    }

    // -------------------------------------------------------------- helpers

    /// <summary>Customer reference AND email key: the trimmed, lower-cased user name.</summary>
    private static string UserKey(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new SubscriptionException(401, "The caller's identity is missing from the token.");
        return userName.Trim().ToLowerInvariant();
    }

    private async Task<int?> FindCustomerIdAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await ProviderFailure.Guard(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = key },
                cancellationToken: ct));
            var customer = response.Customer;
            // Only a customer whose reference really equals the key counts as found.
            return customer?.Id is { } id && string.Equals(customer.Reference, key, StringComparison.OrdinalIgnoreCase) ? id : null;
        }
        catch (ProviderFailure f) when (f.IsNotFound)
        {
            return null;
        }
    }

    /// <summary>Read by reference; else create. A refused create (duplicate reference) or a dropped one is settled by one more read.</summary>
    private async Task<int> EnsureCustomerAsync(string key, Calls calls)
    {
        if (await FindCustomerIdAsync(key, calls.Read) is { } existing)
            return existing;

        try
        {
            var local = key.Split('@')[0];
            var response = await ProviderFailure.Guard(() => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = LastNamePlaceholder,
                            Email = key,
                            Reference = key,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: calls.Write));
            if (response.Customer?.Id is { } id)
                return id;
            throw new ProviderFailure(FailureKind.Unreadable, HttpStatusCode.OK, "no customer id in response", new InvalidOperationException());
        }
        catch (ProviderFailure f) when (!calls.Write.IsCancellationRequested
            && (f.OutcomeUnknown || (f.Kind == FailureKind.Refused && f.Status == HttpStatusCode.UnprocessableEntity)))
        {
            if (await FindCustomerIdAsync(key, calls.Read) is { } found)
                return found;
            throw;
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await ProviderFailure.Guard(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct));

        return response
            .Select(r => r.Subscription)
            .Where(s => s is { Id: not null, Product: not null } && InFamily(s))
            .Select(s => s!)
            .ToList();
    }

    private bool InFamily(Subscription s)
    {
        var family = s.Product?.ProductFamily?.Handle;
        return family is null || string.Equals(family, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await ProviderFailure.Guard(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct));
        return response.Subscription
            ?? throw new ProviderFailure(FailureKind.Unreadable, HttpStatusCode.OK, "no subscription in response", new InvalidOperationException());
    }

    /// <summary>Invariant: a subscription id from the caller must be one of the caller's own customer's subscriptions.</summary>
    private async Task<Subscription> FindOwnedSubscriptionAsync(string key, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(key, ct);
        if (customerId is not null)
        {
            var owned = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
                return owned;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.FirstOrDefault(s => IsOn(s, planHandle) && IsActive(s));

    private static bool IsOn(Subscription s, string planHandle) =>
        string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal);

    private static bool IsActive(Subscription s) => s.State is { } st && st == SubscriptionState.Active;

    private static bool IsCanceled(Subscription s) => s.State is { } st && st == SubscriptionState.Canceled;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        IsActive = IsActive(s),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>
    /// Bounds the whole call (reads also stop when the HTTP client disconnects; writes run on the budget alone)
    /// and turns every provider failure into a caller-safe <see cref="SubscriptionException"/>.
    /// </summary>
    private async Task<T> Run<T>(CancellationToken requestAborted, Func<Calls, Task<T>> work)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, requestAborted);
        try
        {
            return await work(new Calls(linked.Token, budget.Token));
        }
        catch (ProviderFailure f)
        {
            throw Translate(f);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing system did not answer in time; if you were changing a subscription, its outcome is unknown.");
        }
    }

    private SubscriptionException Translate(ProviderFailure f)
    {
        var level = f.Kind == FailureKind.Refused && (int?)f.Status is >= 400 and < 500 ? LogLevel.Warning : LogLevel.Error;
        _logger.Log(level, f.InnerException, "Maxio call failed: {Kind} {Status} {Detail}", f.Kind, (int?)f.Status, f.Detail);

        return f.Kind switch
        {
            FailureKind.Refused when f.Status == HttpStatusCode.UnprocessableEntity =>
                new SubscriptionException(422, $"Billing system refused the request: {f.Detail}"),
            FailureKind.Refused when f.Status == HttpStatusCode.NotFound =>
                new SubscriptionException(404, "Not found."),
            FailureKind.Refused when f.Status == HttpStatusCode.TooManyRequests =>
                new SubscriptionException(503, "The billing system is busy; please retry shortly."),
            FailureKind.Timeout =>
                new SubscriptionException(504, "The billing system did not answer in time; if you were changing a subscription, its outcome is unknown."),
            FailureKind.Unreachable =>
                new SubscriptionException(502, "The billing system is unreachable; if you were changing a subscription, its outcome is unknown."),
            FailureKind.Unreadable =>
                new SubscriptionException(502, "The billing system answered with something unreadable; if you were changing a subscription, its outcome is unknown."),
            _ => new SubscriptionException(502, "The billing system is unavailable."),
        };
    }
}
