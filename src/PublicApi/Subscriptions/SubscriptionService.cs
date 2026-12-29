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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The single class that fronts the Maxio SDK for subscriptions. Maxio is the system of record:
/// the eShop user maps to a Maxio customer through the customer <c>reference</c> (= Identity user id),
/// so no local table exists. Every write is sent once (no SDK retries) and is settled by a read.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(45);
    private const string PlaceholderLastName = "Shopper"; // Identity users carry no names; Maxio requires one

    /// <summary>Retries off: the SDK must never resend a write.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _userManager = userManager;
        _options = options.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Guard(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ReadBudget);
            return await ReadCatalogAsync(cts.Token);
        });

    private async Task<(PlanCatalog Catalog, IReadOnlyList<Product> Products)> ReadProductsAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);
            products.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))!);
            if (batch.Count < PlanPageSize) { complete = true; break; }
        }

        var plans = products.Select(p => new PlanDto(p.Handle!, p.Name ?? p.Handle!, p.Description,
            (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value)).ToList();
        return (new PlanCatalog { Plans = plans, IsComplete = complete }, products);
    }

    private async Task<PlanCatalog> ReadCatalogAsync(CancellationToken ct) => (await ReadProductsAsync(ct)).Catalog;

    /// <summary>Invariant: a plan handle must be a non-archived product of the configured family.</summary>
    private async Task EnsurePlanOfferedAsync(string planHandle, CancellationToken ct)
    {
        var (catalog, _) = await ReadProductsAsync(ct);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            return;
        if (!catalog.IsComplete)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan catalog could not be fully verified; try again later.");
        throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, $"Plan '{planHandle}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string planHandle) =>
        Guard(async () =>
        {
            ValidateHandle(planHandle);
            using var cts = new CancellationTokenSource(OperationBudget);
            var ct = cts.Token;
            var user = await ResolveUserAsync(caller);

            await EnsurePlanOfferedAsync(planHandle, ct);
            var customerId = await EnsureCustomerAsync(user, ct);

            // Settle read: does the user already hold a live subscription to this plan?
            var existing = FindLive(await ListSubscriptionsAsync(customerId, ct), planHandle);
            if (existing != null)
            {
                _logger.LogInformation("Subscribe reused subscription {SubscriptionId} for user {UserId} plan {Plan}", existing.Id, user.Id, planHandle);
                return ToDto(existing);
            }

            Subscription? created = null;
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethod.Remittance },
                    },
                }, SendOnce, ct);
                created = response.Subscription;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || IsUnprocessable(ex))
            {
                // Dropped call or "already exists/in progress": read again, never resend.
                var settled = FindLive(await ListSubscriptionsAsync(customerId, ct), planHandle);
                if (settled == null) throw;
                _logger.LogWarning(ex, "Subscribe settled by read for user {UserId} plan {Plan}", user.Id, planHandle);
                return ToDto(settled);
            }

            if (created?.Id == null)
                throw new SubscriptionException(SubscriptionFailure.Upstream, "Maxio returned an unreadable subscription.");

            // Race reconcile: two concurrent requests may both have created; the lowest id wins for every caller.
            var live = (await ListSubscriptionsAsync(customerId, ct)).Where(s => IsLiveFor(s, planHandle)).OrderBy(s => s.Id).ToList();
            if (live.Count > 1 && live[0].Id != created.Id)
            {
                _logger.LogWarning("Subscribe race for user {UserId}: canceling duplicate {SubscriptionId}", user.Id, created.Id);
                try
                {
                    await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = created.Id.Value }, SendOnce, ct);
                }
                catch (Exception ex) when (ex is SdkException)
                {
                    _logger.LogError(ex, "Could not cancel duplicate subscription {SubscriptionId}", created.Id);
                }
                return ToDto(live[0]);
            }

            _logger.LogInformation("Subscribed user {UserId} customer {CustomerId} subscription {SubscriptionId} plan {Plan}",
                user.Id, customerId, created.Id, planHandle);
            return ToDto(live.FirstOrDefault(s => s.Id == created.Id) ?? created);
        });

    // ------------------------------------------------------------- list mine

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ReadBudget);
            var user = await ResolveUserAsync(caller);
            var customerId = await FindCustomerIdAsync(user.Id, cts.Token);
            if (customerId == null) return Array.Empty<SubscriptionDto>();
            return (await ListSubscriptionsAsync(customerId.Value, cts.Token)).Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string planHandle) =>
        Guard(async () =>
        {
            ValidateHandle(planHandle);
            using var cts = new CancellationTokenSource(OperationBudget);
            var ct = cts.Token;
            var user = await ResolveUserAsync(caller);

            await EnsurePlanOfferedAsync(planHandle, ct);
            var owned = await RequireOwnedAsync(user, subscriptionId, ct);

            if (owned.Product?.Handle == planHandle && IsLive(owned))
                return ToDto(owned);
            if (!(owned.State == SubscriptionState.Active || owned.State == SubscriptionState.Trialing))
                throw new SubscriptionException(SubscriptionFailure.Conflict, "Only an active or trialing subscription can change plan.");

            try
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                    },
                }, SendOnce, ct);
                if (response.Subscription != null) return ToDto(response.Subscription);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || IsUnprocessable(ex))
            {
                var settled = await RequireOwnedAsync(user, subscriptionId, ct);
                if (settled.Product?.Handle != planHandle) throw;
                _logger.LogWarning(ex, "Switch settled by read for subscription {SubscriptionId}", subscriptionId);
                return ToDto(settled);
            }

            return ToDto(await RequireOwnedAsync(user, subscriptionId, ct));
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId) =>
        Guard(async () =>
        {
            using var cts = new CancellationTokenSource(OperationBudget);
            var ct = cts.Token;
            var user = await ResolveUserAsync(caller);
            var owned = await RequireOwnedAsync(user, subscriptionId, ct);

            if (IsEnded(owned)) return ToDto(owned);

            try
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, ct);
                if (response.Subscription != null) return ToDto(response.Subscription);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex) || IsUnprocessable(ex) || IsNotFound(ex))
            {
                var settled = await RequireOwnedAsync(user, subscriptionId, ct);
                if (!IsEnded(settled)) throw;
                _logger.LogWarning(ex, "Cancel settled by read for subscription {SubscriptionId}", subscriptionId);
                return ToDto(settled);
            }

            return ToDto(await RequireOwnedAsync(user, subscriptionId, ct));
        });

    // --------------------------------------------------------------- helpers

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal caller)
    {
        var name = caller.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        if (user == null || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(SubscriptionFailure.Unauthorized, "Unknown user.");
        return user;
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var id = await FindCustomerIdAsync(user.Id, ct);
        if (id != null) return id.Value;

        var email = user.Email!;
        var firstName = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = PlaceholderLastName,
                        Email = email,
                        Reference = user.Id,
                    },
                },
            }, SendOnce, ct);
            if (created.Customer.Id is int newId) return newId;
        }
        catch (Exception ex) when (IsUnknownOutcome(ex) || IsUnprocessable(ex))
        {
            var settled = await FindCustomerIdAsync(user.Id, ct);
            if (settled == null) throw;
            _logger.LogWarning(ex, "Customer create settled by read for user {UserId}", user.Id);
            return settled.Value;
        }

        return await FindCustomerIdAsync(user.Id, ct)
            ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Maxio returned an unreadable customer.");
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s?.Id != null && s.Product != null).ToList()!;
    }

    /// <summary>Invariant: a subscription id must belong to the caller's own Maxio customer.</summary>
    private async Task<Subscription> RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(user.Id, ct);
        var found = customerId == null ? null
            : (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        return found ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private static void ValidateHandle(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, "planHandle is required.");
    }

    private static bool IsLive(Subscription s) =>
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing
        || s.State == SubscriptionState.Assessing || s.State == SubscriptionState.Pending;

    private static bool IsEnded(Subscription s) => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;

    private static bool IsLiveFor(Subscription s, string planHandle) => s.Product?.Handle == planHandle && IsLive(s);

    private static Subscription? FindLive(IEnumerable<Subscription> subs, string planHandle) =>
        subs.Where(s => IsLiveFor(s, planHandle)).OrderBy(s => s.Id).FirstOrDefault();

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents.HasValue ? s.ProductPriceInCents.Value / 100m : null,
        s.State?.Value, IsEnded(s) ? null : s.NextAssessmentAt);

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkConnectionException; // includes SdkTimeoutException

    private static bool IsUnprocessable(Exception ex) => ex is ApiException api && (int)api.StatusCode == 422;

    private static bool IsNotFound(Exception ex) => ex is ApiException api && api.StatusCode == HttpStatusCode.NotFound;

    /// <summary>Translates SDK failures into caller-safe <see cref="SubscriptionException"/>s.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio call failed with HTTP {Status}: {Body}", status, DescribeBody(ex));
            if (status == 422)
                throw new SubscriptionException(SubscriptionFailure.Rejected, "Maxio rejected the request.", ex);
            if (status == 404)
                throw new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider failed to process the request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio response unreadable (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkException ex) when (ex is SdkConnectionException)
        {
            _logger.LogError(ex, "Maxio unreachable or timed out; the outcome of a write is unknown");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider did not answer in time; please check your subscriptions and retry.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio SDK failure");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Subscription operation exceeded its budget or was aborted; a write's outcome may be unknown");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The operation did not finish in time; please check your subscriptions and retry.", ex);
        }
    }

    private static string DescribeBody(ApiException ex) => ex switch
    {
        ApiException<RawError> raw => raw.Error.ReadAsString(),
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : "unrecognized error body",
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : "unrecognized error body",
        _ => ex.GetType().Name,
    };
}
