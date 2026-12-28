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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts the Maxio SDK. Maxio is the system of record: a shopper is found there by customer reference
/// (= the eShop user id) and no state is kept locally.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlansPageSize = 200;
    private const int MaxPlanPages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly string _familyHandle;

    public SubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        Converge converge, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _userManager = userManager;
        _converge = converge;
        _logger = logger;
        _familyHandle = settings.Value.ProductFamilyHandle!.Trim();
    }

    // ---------------------------------------------------------------- plans

    public Task<IReadOnlyList<PlanDto>> GetPlansAsync(CancellationToken ct) =>
        Guard("list plans", () => Bounded(async token =>
        {
            var plans = await LoadOfferedAsync(token);
            return (IReadOnlyList<PlanDto>)plans.Values.Select(ToPlanDto).OrderBy(p => p.PriceInCents).ToList();
        }, ct));

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guard("subscribe", async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionServiceException(400, "planHandle is required.");
            planHandle = planHandle.Trim();

            var user = await GetUserAsync(userName);

            // the invariant: only plans the configured family offers
            var offered = await Bounded(LoadOfferedAsync, ct);
            if (!offered.ContainsKey(planHandle))
                throw new SubscriptionServiceException(422, $"Plan '{planHandle}' is not available.");

            // writes run on the call budget alone: a caller hanging up must not cut a write Maxio may be carrying out
            using var cts = new CancellationTokenSource(CallBudget);
            var token = cts.Token;

            var customer = await EnsureCustomerAsync(user, token);
            var customerId = customer.Id!.Value;

            var sub = await _converge.Once($"subscribe:{user.Id}:{planHandle}",
                async t => (await ListLiveAsync(customerId, t)).FirstOrDefault(s => s.Product?.Handle == planHandle),
                async t =>
                {
                    var existing = await ListSubscriptionsAsync(customerId, t);
                    var n = existing.Count(s => s.Product?.Handle == planHandle) + 1;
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
                                        ProductHandle = planHandle,
                                        CustomerId = customerId,
                                        Reference = $"{user.Id}:{planHandle}:{n}",
                                        // no card capture: the shopper is invoiced (remittance) rather than charged automatically
                                        PaymentCollectionMethod = CollectionMethod.Remittance
                                    }
                                }
                            }, cancellationToken: t);
                    }
                    catch (ApiException<CreateSubscriptionError> ex)
                    {
                        if (ex.Error.TryGetErrorListResponseModel(out var list))
                            _logger.LogWarning("Maxio rejected subscribe: {Errors}", string.Join("; ", list.Errors));
                        throw;
                    }
                    return created.Subscription
                        ?? throw new SubscriptionServiceException(502, "Billing system returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} on plan {Plan} ensured for user {UserId}", sub.Id, planHandle, user.Id);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- list

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Guard("list subscriptions", () => Bounded(async token =>
        {
            var user = await GetUserAsync(userName);
            var customer = await FindCustomerAsync(user.Id, token);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();

            var offered = await LoadOfferedAsync(token);
            var subs = await ListSubscriptionsAsync(customer.Id.Value, token);
            return (IReadOnlyList<SubscriptionDto>)subs
                .Where(s => s.Product?.Handle is { } h && offered.ContainsKey(h))
                .Select(ToDto)
                .ToList();
        }, ct));

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard("switch plan", async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionServiceException(400, "planHandle is required.");
            planHandle = planHandle.Trim();

            var user = await GetUserAsync(userName);
            var current = await Bounded(async t => await GetOwnedAsync(user, subscriptionId, t), ct);

            var offered = await Bounded(LoadOfferedAsync, ct);
            if (current.Product?.Handle is not { } currentHandle || !offered.ContainsKey(currentHandle))
                throw new SubscriptionServiceException(404, "Subscription not found.");
            if (!offered.ContainsKey(planHandle))
                throw new SubscriptionServiceException(422, $"Plan '{planHandle}' is not available.");

            using var cts = new CancellationTokenSource(CallBudget);
            var token = cts.Token;

            var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s?.Product?.Handle == planHandle ? s : null;
                },
                async t =>
                {
                    if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
                        throw new SubscriptionServiceException(422, "Only an active subscription can switch plans.");
                    SubscriptionResponse migrated;
                    try
                    {
                        migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration
                                    {
                                        ProductHandle = planHandle,
                                        PreservePeriod = true // keep the billing date; Maxio prorates the change
                                    }
                                }
                            }, cancellationToken: t);
                    }
                    catch (ApiException<MigrateSubscriptionProductError> ex)
                    {
                        if (ex.Error.TryGetErrorListResponseModel(out var list))
                            _logger.LogWarning("Maxio rejected plan switch: {Errors}", string.Join("; ", list.Errors));
                        throw;
                    }
                    return migrated.Subscription
                        ?? throw new SubscriptionServiceException(502, "Billing system returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, planHandle);
            return ToDto(result);
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", async () =>
        {
            var user = await GetUserAsync(userName);
            await Bounded(async t => await GetOwnedAsync(user, subscriptionId, t), ct);

            using var cts = new CancellationTokenSource(CallBudget);
            var token = cts.Token;

            var result = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, t);
                    return s?.State == SubscriptionState.Canceled ? s : null;
                },
                async t =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
                    return canceled.Subscription
                        ?? throw new SubscriptionServiceException(502, "Billing system returned no subscription.");
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(result);
        });

    // ---------------------------------------------------------------- helpers: Maxio reads

    /// <summary>Handle -> product for the non-archived products of the configured family (the "offered set").</summary>
    private async Task<Dictionary<string, Product>> LoadOfferedAsync(CancellationToken ct)
    {
        var plans = new Dictionary<string, Product>(StringComparer.Ordinal);
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages)
                throw new SubscriptionServiceException(503, "Plan catalog is too large to read completely.");
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _familyHandle,
                    Page = page,
                    PerPage = PlansPageSize
                }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.Handle is { Length: > 0 } h && p.ArchivedAt is null)
                    plans[h] = p;
            }
            if (batch.Count < PlansPageSize) break;
        }
        return plans;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = response.Customer;
            return c.Id is not null && c.Reference == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionServiceException(422, "Your account needs an email address before you can subscribe.");

        return await _converge.Once($"customer:{user.Id}",
            t => FindCustomerAsync(user.Id, t),
            async t =>
            {
                var (first, last) = SplitName(user);
                var created = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = user.Email,
                                Reference = user.Id
                            }
                        }
                    }, cancellationToken: t);
                return created.Customer;
            }, ct);
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<IReadOnlyList<Subscription>> ListLiveAsync(int customerId, CancellationToken ct) =>
        (await ListSubscriptionsAsync(customerId, ct)).Where(IsLive).ToList();

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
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

    /// <summary>Reads a subscription and requires it to belong to the caller; a stranger's id looks like a missing one.</summary>
    private async Task<Subscription> GetOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub is null || sub.Customer?.Reference != user.Id)
            throw new SubscriptionServiceException(404, "Subscription not found.");
        return sub;
    }

    private async Task<ApplicationUser> GetUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionServiceException(401, "Unknown user.");
    }

    private static (string First, string Last) SplitName(ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return (first, last);
    }

    // ---------------------------------------------------------------- helpers: mapping

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? p.Handle ?? "",
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    // ---------------------------------------------------------------- helpers: budget & error translation

    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return await call(cts.Token);
    }

    /// <summary>One ladder for every SDK failure: caller faults keep their meaning, ours become 5xx, nothing internal leaks.</summary>
    private async Task<T> Guard<T>(string action, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionServiceException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio refused '{Action}' with HTTP {Status}", action, status);
            // our credentials or our quota are not the caller's problem; an unreadable reply is an unknown
            throw status switch
            {
                404 => new SubscriptionServiceException(404, "Not found.", ex),
                422 => new SubscriptionServiceException(422, "The billing system rejected the request.", ex),
                409 => new SubscriptionServiceException(409, "The request conflicts with the current state.", ex),
                429 => new SubscriptionServiceException(503, "Billing is temporarily unavailable.", ex),
                _ => new SubscriptionServiceException(502, "Billing system error.", ex)
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out during '{Action}'", action);
            throw new SubscriptionServiceException(504, "Billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable during '{Action}'", action);
            throw new SubscriptionServiceException(502, "Billing system unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable ('{Action}')", action);
            throw new SubscriptionServiceException(502, "Billing system unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionServiceException(504, "Billing system did not answer in time.", ex);
        }
    }
}
