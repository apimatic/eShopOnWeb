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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription use cases on top of Maxio Advanced Billing (the system of record).
/// The eShopOnWeb user is linked to a Maxio customer through the customer's
/// <c>reference</c> (= ApplicationUser.Id); nothing is stored locally.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    public const string DefaultPlanHandle = "eshop-pro";

    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(30);

    // Every write goes out once: the SDK must never resend it.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(30) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionCoordinator _coordinator;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users,
        SubscriptionCoordinator coordinator,
        IAppLogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _coordinator = coordinator;
        _logger = logger;
    }

    private sealed record CustomerRef(int Id);

    // ---------------------------------------------------------------- budgets

    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _budget = new(CallBudget);
        private readonly CancellationTokenSource _linked;

        public Budget(CancellationToken requestAborted)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _budget.Token);
        }

        /// <summary>Reads stop when the caller disconnects or the budget ends.</summary>
        public CancellationToken Read => _linked.Token;

        /// <summary>Writes run on the budget alone: a hang-up never cuts one after Maxio may have acted.</summary>
        public CancellationToken Write => _budget.Token;

        public void Dispose()
        {
            _linked.Dispose();
            _budget.Dispose();
        }
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanList> ListPlansAsync(CancellationToken ct) => GuardAsync(async () =>
    {
        using var budget = new Budget(ct);
        var (plans, truncated) = await FetchPlansAsync(budget.Read);
        return new PlanList(plans.Select(ToPlanDto).ToList(), truncated);
    });

    private async Task<(List<Product> Plans, bool Truncated)> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        var familyId = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var items = await _coordinator.ThrottledAsync(
                () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest { ProductFamilyId = familyId, Page = p, PerPage = PerPage },
                    cancellationToken: ct), ct);

            plans.AddRange(items
                .Select(i => i.Product)
                .Where(pr => !string.IsNullOrEmpty(pr.Handle) && pr.ArchivedAt is null));

            if (items.Count < PerPage)
                return (plans, false);
        }

        return (plans, true);
    }

    /// <summary>Invariant: only a plan the configured family offers may be subscribed or switched to.</summary>
    private async Task<Product> ResolveOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await FetchPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
            return plan;
        if (truncated)
            throw new SubscriptionException(503, "The list of offered plans is too large to verify the requested plan; try again later.");
        throw new SubscriptionException(400, $"Plan '{handle}' is not offered.");
    }

    // -------------------------------------------------------------- customers

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        if (user is null)
            throw new SubscriptionException(401, "Unknown user.");
        return user;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _coordinator.ThrottledAsync(
                () => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // a genuine "no such customer" answer, nothing else
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, Budget budget)
    {
        var existing = await FindCustomerIdAsync(user.Id, budget.Read);
        if (existing is not null)
            return existing.Value;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The account has no email address; a billing customer cannot be created.");

        var first = user.Email.Split('@')[0];
        var (customer, _) = await RepeatableWriteAsync<CustomerRef>(
            "create customer",
            proof: async ct => await FindCustomerIdAsync(user.Id, ct) is { } id ? new CustomerRef(id) : null,
            write: async ct =>
            {
                var created = await _coordinator.ThrottledAsync(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = "Shopper",
                                Email = user.Email,
                                Reference = user.Id,
                                Organization = user.Email
                            }
                        }
                    }, WriteOnce, ct), ct);
                return created.Customer.Id is { } newId ? new CustomerRef(newId) : null;
            },
            budget);

        return customer?.Id ?? throw new SubscriptionException(502, "Billing returned an unreadable customer.");
    }

    // ---------------------------------------------------------- subscriptions

    private async Task<(List<MaxioSubscription> Items, bool Truncated)> FetchSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var list = await _coordinator.ThrottledAsync(
                () => _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PerPage },
                    cancellationToken: ct), ct);

            items.AddRange(list.Select(s => s.Subscription).Where(s => s is not null)!);
            if (list.Count < PerPage)
                return (items, false);
        }

        return (items, true);
    }

    public Task<SubscriptionList> ListMineAsync(string userName, CancellationToken ct) => GuardAsync(async () =>
    {
        using var budget = new Budget(ct);
        var user = await ResolveUserAsync(userName);
        var customerId = await FindCustomerIdAsync(user.Id, budget.Read);
        if (customerId is null)
            return new SubscriptionList([], false); // never list unfiltered, never create from a read

        var (items, truncated) = await FetchSubscriptionsAsync(customerId.Value, budget.Read);
        return new SubscriptionList(items.Select(ToDto).ToList(), truncated);
    });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) => GuardAsync(async () =>
    {
        using var budget = new Budget(ct);
        var handle = string.IsNullOrWhiteSpace(planHandle) ? DefaultPlanHandle : planHandle.Trim();
        var user = await ResolveUserAsync(userName);
        await ResolveOfferedPlanAsync(handle, budget.Read);

        return await _coordinator.TakeTurnAsync(user.Id, async () =>
        {
            var customerId = await EnsureCustomerAsync(user, budget);

            async Task<MaxioSubscription?> Proof(CancellationToken c)
            {
                var (items, truncated) = await FetchSubscriptionsAsync(customerId, c);
                var match = items.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);
                if (match is null && truncated)
                    throw new SubscriptionException(503, "Existing subscriptions could not be fully checked; try again later.");
                return match;
            }

            var (sub, created) = await RepeatableWriteAsync(
                "create subscription",
                Proof,
                async c => (await _coordinator.ThrottledAsync(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // No card is captured: bill by invoice (remittance) so no payment method is required.
                                PaymentCollectionMethod = CollectionMethod.Remittance
                            }
                        }
                    }, WriteOnce, c), c)).Subscription ?? throw Unreadable(),
                budget);

            if (!created)
                return ToDto(sub!);

            // Confirm what Maxio now holds rather than trusting the create response.
            var confirmed = await ReadSubscriptionAsync(sub!.Id!.Value, budget.Read);
            if (confirmed.Product?.Handle != handle || !IsEntitled(confirmed))
            {
                _logger.LogWarning($"Subscription {confirmed.Id} created in state '{confirmed.State}' on plan '{confirmed.Product?.Handle}', expected an active '{handle}'.");
                throw new SubscriptionException(502, $"The subscription was created but is in state '{confirmed.State}', not active.");
            }

            _logger.LogInformation($"User {user.Id} subscribed (subscription {confirmed.Id}, plan {handle}).");
            return ToDto(confirmed);
        }, budget.Read);
    });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) => GuardAsync(async () =>
    {
        using var budget = new Budget(ct);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var handle = planHandle.Trim();
        var user = await ResolveUserAsync(userName);

        return await _coordinator.TakeTurnAsync("sub:" + subscriptionId, async () =>
        {
            var current = await LoadOwnedAsync(user, subscriptionId, budget.Read);
            await ResolveOfferedPlanAsync(handle, budget.Read);
            if (IsLive(current) && current.Product?.Handle == handle)
                return ToDto(current); // already there: a repeat

            async Task<MaxioSubscription?> Proof(CancellationToken c)
            {
                var s = await ReadSubscriptionAsync(subscriptionId, c);
                return IsLive(s) && s.Product?.Handle == handle ? s : null;
            }

            var (sub, _) = await RepeatableWriteAsync(
                "switch plan",
                Proof,
                async c => (await _coordinator.ThrottledAsync(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, WriteOnce, c), c)).Subscription ?? throw Unreadable(),
                budget);

            var confirmed = await ReadSubscriptionAsync(subscriptionId, budget.Read);
            if (confirmed.Product?.Handle != handle)
                throw new SubscriptionException(502, "The plan change could not be confirmed.");

            _logger.LogInformation($"User {user.Id} switched subscription {subscriptionId} to plan {handle}.");
            return ToDto(confirmed);
        }, budget.Read);
    });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) => GuardAsync(async () =>
    {
        using var budget = new Budget(ct);
        var user = await ResolveUserAsync(userName);

        return await _coordinator.TakeTurnAsync("sub:" + subscriptionId, async () =>
        {
            var current = await LoadOwnedAsync(user, subscriptionId, budget.Read);
            if (current.State == SubscriptionState.Canceled)
                return ToDto(current); // already canceled: a repeat

            async Task<MaxioSubscription?> Proof(CancellationToken c)
            {
                var s = await ReadSubscriptionAsync(subscriptionId, c);
                return s.State == SubscriptionState.Canceled ? s : null;
            }

            await RepeatableWriteAsync(
                "cancel subscription",
                Proof,
                async c => (await _coordinator.ThrottledAsync(() => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOnce, c), c)).Subscription ?? throw Unreadable(),
                budget);

            var confirmed = await ReadSubscriptionAsync(subscriptionId, budget.Read);
            if (confirmed.State != SubscriptionState.Canceled)
                throw new SubscriptionException(502, "The cancellation could not be confirmed.");

            _logger.LogInformation($"User {user.Id} canceled subscription {subscriptionId}.");
            return ToDto(confirmed);
        }, budget.Read);
    });

    private async Task<MaxioSubscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var response = await _coordinator.ThrottledAsync(
            () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
        return response.Subscription ?? throw Unreadable();
    }

    /// <summary>Invariant: a subscription acted on must be the caller's own. Another user's answers 404.</summary>
    private async Task<MaxioSubscription> LoadOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        MaxioSubscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.", ex);
        }

        if (!string.Equals(sub.Customer?.Reference, user.Id, StringComparison.Ordinal))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    // ------------------------------------------------------ write + reconcile

    /// <summary>
    /// Read first (a match is the success); else send the write once; after a dropped
    /// connection/timeout, or a 422 refusal, read once more: a match is the success.
    /// Any other error answer stands.
    /// </summary>
    private async Task<(T? Value, bool Created)> RepeatableWriteAsync<T>(
        string what,
        Func<CancellationToken, Task<T?>> proof,
        Func<CancellationToken, Task<T?>> write,
        Budget budget) where T : class
    {
        var found = await proof(budget.Read);
        if (found is not null)
        {
            _logger.LogWarning($"{what}: already done, answered from a read.");
            return (found, false);
        }

        try
        {
            return (await write(budget.Write), true);
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsRefusal(ex))
        {
            // The write may have landed (or the refusal says it exists): ask once more, on a
            // fresh short budget because the call budget may be spent.
            using var recheck = new CancellationTokenSource(ReconcileBudget);
            T? again;
            try { again = await proof(recheck.Token); }
            catch (Exception readEx) when (readEx is not SubscriptionException)
            {
                throw Translate(what, ex);
            }

            if (again is not null)
            {
                _logger.LogWarning($"{what}: outcome reconciled by a read after {ex.GetType().Name}.");
                return (again, false);
            }

            throw IsAmbiguous(ex)
                ? new SubscriptionException(ex is SdkTimeoutException or OperationCanceledException ? 504 : 502,
                    "The outcome of the request could not be confirmed. Check your subscriptions before trying again.", ex)
                : Translate(what, ex);
        }
    }

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException or OperationCanceledException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    private static bool IsRefusal(Exception ex) => ex is ApiException a && (int)a.StatusCode == 422;

    // --------------------------------------------------------- error boundary

    private async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw; // the caller went away
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate("billing call", ex);
        }
    }

    private SubscriptionException Translate(string what, Exception ex)
    {
        switch (ex)
        {
            case SubscriptionException s:
                return s;
            case SdkTimeoutException:
                _logger.LogWarning($"{what}: Maxio timed out.");
                return new SubscriptionException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning($"{what}: Maxio unreachable.");
                return new SubscriptionException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogWarning($"{what}: Maxio credentials are missing or could not be applied.");
                return new SubscriptionException(502, "The billing system is unavailable.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                _logger.LogWarning($"{what}: Maxio answered {status}. {Detail(api)}");
                return status switch
                {
                    404 => new SubscriptionException(404, "Not found.", ex),
                    400 or 422 => new SubscriptionException(422, Detail(api) is { Length: > 0 } d ? d : "The billing system rejected the request.", ex),
                    401 or 403 => new SubscriptionException(502, "The billing system is unavailable.", ex),
                    429 => new SubscriptionException(503, "The billing system is busy; try again shortly.", ex),
                    409 => new SubscriptionException(409, "The request conflicts with the current billing state.", ex),
                    _ => new SubscriptionException(502, "The billing system could not process the request.", ex),
                };
            }
            default:
                return new SubscriptionException(502, "The billing system could not process the request.", ex);
        }
    }

    private static string Detail(ApiException api)
    {
        switch (api)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                                                              && c.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<RawError>:
                return "";
            default:
                return "";
        }
    }

    private static SubscriptionException Unreadable() =>
        new(502, "The billing system returned a response that could not be processed.");

    // ----------------------------------------------------------------- mapping

    private static bool IsLive(MaxioSubscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled
        && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate
        && s.State != SubscriptionState.TrialEnded;

    private static bool IsEntitled(MaxioSubscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing || s.State == SubscriptionState.Assessing;

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(MaxioSubscription s)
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
            NextBillingDate = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt
        };
    }
}
