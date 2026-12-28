using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<(List<PlanDto> Plans, bool IsComplete)> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<(List<SubscriptionDto> Subscriptions, bool IsComplete)> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>Limits concurrent calls to Maxio (the site allows a small number of in-flight requests).</summary>
public sealed class MaxioGate
{
    private readonly SemaphoreSlim _slots = new(4, 4);

    public async Task<T> Run<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try { return await call(); }
        finally { _slots.Release(); }
    }
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const string UserKeyPrefix = "eshop-user:";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Converge _converge;
    private readonly MaxioGate _gate;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> users, Converge converge, MaxioGate gate, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _users = users;
        _converge = converge;
        _gate = gate;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------------

    public Task<(List<PlanDto> Plans, bool IsComplete)> ListPlansAsync(CancellationToken ct) =>
        Reads(async token =>
        {
            var (products, complete) = await FetchPlansAsync(token);
            return (products.Select(ToPlanDto).ToList(), complete);
        }, ct);

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Writes(async token =>
        {
            await RequireOfferedPlanAsync(planHandle, token);
            var user = await ResolveUserAsync(userName);
            var customer = await EnsureCustomerAsync(user, token);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an invalid customer.");

            var subscription = await _converge.Once($"subscription:{customerId}:{planHandle}",
                async t =>
                {
                    var (subs, complete) = await FetchSubscriptionsAsync(customerId, t);
                    if (!complete) throw new SubscriptionException(503, "Unable to verify existing subscriptions right now.");
                    return subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
                },
                async t =>
                {
                    var response = await _gate.Run(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // No card is captured by this API: collect by invoice (remittance) instead of charging a card.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                    Reference = $"{UserKeyPrefix}{user.Id}:{planHandle}",
                                },
                            },
                        }, cancellationToken: t), t);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an invalid subscription.");
                }, token);

            _logger.LogInformation("Subscribed customer {CustomerId} to {Plan} (subscription {SubscriptionId})",
                customerId, planHandle, subscription.Id);
            return ToSubscriptionDto(subscription);
        }, ct);

    public Task<(List<SubscriptionDto> Subscriptions, bool IsComplete)> ListMineAsync(string userName, CancellationToken ct) =>
        Reads(async token =>
        {
            var user = await ResolveUserAsync(userName);
            var customer = await FindCustomerAsync(UserKey(user), token);
            if (customer?.Id is not { } customerId)
                return (new List<SubscriptionDto>(), true);
            var (subs, complete) = await FetchSubscriptionsAsync(customerId, token);
            return (subs.Select(ToSubscriptionDto).ToList(), complete);
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Writes(async token =>
        {
            await RequireOfferedPlanAsync(planHandle, token);
            var owned = await RequireOwnedAsync(userName, subscriptionId, token);
            if (!IsLive(owned))
                throw new SubscriptionException(409, "Subscription is not active.");

            var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return current.Product?.Handle == planHandle ? current : null;
                },
                async t =>
                {
                    var response = await _gate.Run(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, cancellationToken: t), t);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an invalid subscription.");
                }, token);

            _logger.LogInformation("Switched subscription {SubscriptionId} to {Plan}", subscriptionId, planHandle);
            return ToSubscriptionDto(result);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Writes(async token =>
        {
            await RequireOwnedAsync(userName, subscriptionId, token);

            var result = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return IsLive(current) ? null : current;
                },
                async t =>
                {
                    var response = await _gate.Run(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), t);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an invalid subscription.");
                }, token);

            _logger.LogInformation("Canceled subscription {SubscriptionId}", subscriptionId);
            return ToSubscriptionDto(result);
        }, ct);

    // ---- budget + error translation ----------------------------------------------------------------------

    /// <summary>A read: bounded by the budget and by the caller hanging up.</summary>
    private async Task<T> Reads<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return await Translate(() => call(cts.Token));
    }

    /// <summary>A write: bounded by the budget only, so a hang-up never cuts a write the provider is carrying out.</summary>
    private async Task<T> Writes<T>(Func<CancellationToken, Task<T>> call, CancellationToken _)
    {
        using var cts = new CancellationTokenSource(Budget);
        return await Translate(() => call(cts.Token));
    }

    private async Task<T> Translate<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            throw Refusal(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var list) ? list : null, ex);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
        {
            throw Refusal(ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var list) ? list : null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable response from billing provider");
            throw new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Refusal(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing provider timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing provider unreachable");
            throw new SubscriptionException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing provider credentials missing or rejected");
            throw new SubscriptionException(502, "Billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "The request was cancelled or exceeded its time budget.", ex);
        }
    }

    private SubscriptionException Refusal(HttpStatusCode status, ErrorListResponseModel? errors, ApiException ex)
    {
        var code = (int)status;
        _logger.LogWarning("Billing provider answered {Status} for {Method} {Uri}", code, ex.Method, ex.RequestUri);
        // Our credentials / our quota are not the caller's problem.
        if (code is 401 or 403) return new SubscriptionException(502, "Billing is temporarily unavailable.", ex);
        if (code == 429) return new SubscriptionException(503, "Billing is temporarily busy, try again shortly.", ex);
        if (code == 404) return new SubscriptionException(404, "Not found.", ex);
        if (code is >= 400 and < 500)
        {
            var detail = errors is { Errors.Count: > 0 } ? string.Join("; ", errors.Errors) : "The billing provider refused the request.";
            return new SubscriptionException(code == 422 ? 422 : 400, detail, ex);
        }
        return new SubscriptionException(502, "The billing provider failed to process the request.", ex);
    }

    // ---- provider reads ----------------------------------------------------------------------------------

    private async Task<(List<Product> Products, bool Complete)> FetchPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _gate.Run(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct), ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (batch.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    private async Task<(List<Subscription> Subscriptions, bool Complete)> FetchSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _gate.Run(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct), ct);
            all.AddRange(batch.Select(b => b.Subscription).OfType<Subscription>().Where(InConfiguredFamily));
            if (batch.Count < PerPage) return (all, true);
        }
        return (all, false);
    }

    private bool InConfiguredFamily(Subscription s) =>
        s.Product is { } p
        && string.Equals(p.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var response = await _gate.Run(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct), ct);
        return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an invalid subscription.");
    }

    private async Task<Customer?> FindCustomerAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await _gate.Run(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: ct), ct);
            return response.Customer is { } c && c.Reference == key ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---- invariants --------------------------------------------------------------------------------------

    /// <summary>A plan handle must be one the plan listing offers for the configured family.</summary>
    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var (plans, complete) = await FetchPlansAsync(ct);
        if (plans.Any(p => p.Handle == planHandle)) return;
        if (!complete) throw new SubscriptionException(503, "Unable to verify the plan right now.");
        throw new SubscriptionException(400, $"Plan '{planHandle}' is not offered.");
    }

    /// <summary>The subscription id must belong to the caller's Maxio customer; a foreign or unknown id is "not found".</summary>
    private async Task<Subscription> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        var customer = await FindCustomerAsync(UserKey(user), ct);
        if (customer?.Id is not { } customerId)
            throw new SubscriptionException(404, "Subscription not found.");
        var (subs, complete) = await FetchSubscriptionsAsync(customerId, ct);
        var owned = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (owned is null)
        {
            if (!complete) throw new SubscriptionException(503, "Unable to verify the subscription right now.");
            throw new SubscriptionException(404, "Subscription not found.");
        }
        return owned;
    }

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private static string UserKey(ApplicationUser user) => $"{UserKeyPrefix}{user.Id}";

    private Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var key = UserKey(user);
        var email = user.Email ?? (user.UserName?.Contains('@') == true ? user.UserName : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(400, "Your account needs an email address before subscribing.");
        var name = user.UserName ?? email;

        return _converge.Once($"customer:{key}",
            t => FindCustomerAsync(key, t),
            async t =>
            {
                var response = await _gate.Run(() => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = name,
                                LastName = name,
                                Email = email,
                                Reference = key,
                            },
                        },
                    }, cancellationToken: t), t);
                return response.Customer ?? throw new SubscriptionException(502, "Billing provider returned an invalid customer.");
            }, ct);
    }

    // ---- mapping -----------------------------------------------------------------------------------------

    /// <summary>Live = anything but an end-of-life state.</summary>
    private static bool IsLive(Subscription s) =>
        s.State is { } st
        && !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate
             || st == SubscriptionState.TrialEnded || st == SubscriptionState.OnHold || st == SubscriptionState.Suspended);

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToSubscriptionDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? 0,
        State = s.State?.Value,
        IsActive = IsLive(s),
        NextBillingDate = s.NextAssessmentAt,
    };
}
