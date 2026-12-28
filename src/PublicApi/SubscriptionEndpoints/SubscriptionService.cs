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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated)> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId);
}

/// <summary>
/// Maxio is the system of record: nothing is stored locally. The Maxio customer's Reference is the
/// eShop user name taken from the JWT (one customer per user, ever).
/// </summary>
public class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;                                   // page cap; the result reports Truncated
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60); // whole-call budget for one flow

    // Subscription states in which the user no longer holds the subscription.
    private static readonly HashSet<string> NotLiveStates = new(StringComparer.Ordinal)
        { "canceled", "expired", "failed_to_create", "trial_ended", "unpaid" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, UserManager<ApplicationUser> userManager,
        IAppLogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public Task<(IReadOnlyList<SubscriptionPlanDto>, bool)> ListPlansAsync(CancellationToken ct) =>
        Guard(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ReadBudget);
            var (products, truncated) = await FetchPlansAsync(cts.Token);
            return ((IReadOnlyList<SubscriptionPlanDto>)products.Select(ToPlanDto).ToList(), truncated);
        });

    public Task<(IReadOnlyList<SubscriptionDto>, bool)> ListMineAsync(string userName, CancellationToken ct) =>
        Guard(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ReadBudget);
            ct = cts.Token;
            var customer = await FindCustomerAsync(userName, ct);
            if (customer?.Id is not int customerId)
                return ((IReadOnlyList<SubscriptionDto>)new List<SubscriptionDto>(), false);
            var (subs, truncated) = await FetchSubscriptionsAsync(customerId, ct);
            return ((IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList(), truncated);
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle) =>
        Guard(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "planHandle is required.");
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;

            // Cross-operation invariant: only plans of this app's family can be subscribed to.
            await RequireOfferedPlanAsync(planHandle, ct);

            var customer = await EnsureCustomerAsync(userName, ct);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer id.");

            var held = await _converge.Once<Subscription>($"subscribe:{userName}|{planHandle}",
                async c => await FindLiveSubscriptionOnPlanAsync(customerId, planHandle, c),
                async c =>
                {
                    var resp = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                            }
                        }
                    }, cancellationToken: c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);
            _logger.LogInformation($"Subscription {held.Id} held by {userName} on plan {planHandle} state {held.State?.Value}");
            return ToDto(held);
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle) =>
        Guard(async () =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(400, "planHandle is required.");
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;

            await RequireOfferedPlanAsync(planHandle, ct);
            await RequireOwnedAsync(userName, subscriptionId, ct);

            var result = await _converge.Once<Subscription>($"switch:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s != null && IsLive(s) && s.Product?.Handle == planHandle ? s : null;
                },
                async c =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, c);
                    if (current == null || !IsLive(current))
                        throw new SubscriptionException(409, "The subscription is not active, so it cannot be switched.");
                    var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);
            _logger.LogInformation($"Subscription {subscriptionId} of {userName} is on plan {planHandle}");
            return ToDto(result);
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId) =>
        Guard(async () =>
        {
            using var cts = new CancellationTokenSource(WriteBudget);
            var ct = cts.Token;
            await RequireOwnedAsync(userName, subscriptionId, ct);

            var result = await _converge.Once<Subscription>($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s != null && !IsLive(s) ? s : null;
                },
                async c =>
                {
                    var resp = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c);
                    return resp.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);
            _logger.LogInformation($"Subscription {subscriptionId} of {userName} is {result.State?.Value}");
            return ToDto(result);
        });

    // ---------------------------------------------------------------- helpers

    private async Task<(List<Product> Products, bool Truncated)> FetchPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p.Handle != null && p.ArchivedAt == null));
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<(List<Subscription> Subs, bool Truncated)> FetchSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).OfType<Subscription>());
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await FetchPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan == null)
        {
            if (truncated) throw new SubscriptionException(503, "The plan list could not be read completely; try again later.");
            throw new SubscriptionException(400, $"'{planHandle}' is not an available subscription plan.");
        }
        if (plan.RequireCreditCard == true)
            throw new SubscriptionException(400, $"Plan '{planHandle}' requires a payment method, which is not supported.");
    }

    private async Task<Subscription?> FindLiveSubscriptionOnPlanAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subs, truncated) = await FetchSubscriptionsAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
        if (match == null && truncated)
            throw new SubscriptionException(503, "Existing subscriptions could not be read completely; try again later.");
        return match;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Only the caller's own subscriptions are reachable; a foreign or unknown id is "not found".</summary>
    private async Task RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userName, ct);
        var sub = customer?.Id == null ? null : await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub == null || sub.Customer?.Id != customer!.Id)
            throw new SubscriptionException(404, "Subscription not found.");
    }

    private async Task<Customer?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var email = await ResolveEmailAsync(userName);
        var local = email.Split('@')[0];
        return await _converge.Once<Customer>($"customer:{userName}",
            c => FindCustomerAsync(userName, c),
            async c => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        // Customer names are not known to eShopOnWeb: derived from the account email.
                        FirstName = local,
                        LastName = "(eShopOnWeb)",
                        Email = email,
                        Reference = userName
                    }
                }
            }, cancellationToken: c)).Customer ?? throw new SubscriptionException(502, "Billing provider returned no customer."),
            ct);
    }

    private async Task<string> ResolveEmailAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email)) email = userName;
        return email.Contains('@') ? email : $"{email}@users.eshoponweb.invalid";
    }

    private static bool IsLive(Subscription s) => s.State != null && !NotLiveStates.Contains(s.State.Value);

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
        CanceledAt = s.CanceledAt
    };

    /// <summary>The single place SDK failures become caller-facing statuses.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex) { throw Translate(ex, ex.Error.Match(
            onErrorListResponseModel: e => string.Join("; ", e.Errors), otherwise: r => "")); }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex) { throw Translate(ex, ex.Error.Match(
            onErrorListResponseModel: e => string.Join("; ", e.Errors), otherwise: r => "")); }
        catch (ApiException ex) { throw Translate(ex, ""); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning($"Maxio timed out: {ex.Message}");
            throw new SubscriptionException(504, "The billing provider did not answer in time; please check your subscriptions and retry.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning($"Maxio unreachable: {ex.Message}");
            throw new SubscriptionException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogWarning($"Maxio credentials rejected/missing: {ex.Message}");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex, string detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning($"Maxio answered {status} for {ex.Method} {ex.RequestUri?.AbsolutePath}: {detail}");
        return status switch
        {
            401 or 403 => new SubscriptionException(502, "The billing provider is unavailable.", ex),
            429 => new SubscriptionException(503, "The billing provider is busy; try again shortly.", ex),
            404 => new SubscriptionException(404, "Not found.", ex),
            >= 400 and < 500 => new SubscriptionException(422,
                string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex),
            _ => new SubscriptionException(502, "The billing provider failed to process the request.", ex)
        };
    }
}
