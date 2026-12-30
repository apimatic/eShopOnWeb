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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one place that talks to Maxio. Owns: whole-call budget, write retry policy (none at SDK level;
/// <see cref="Converge"/> owns every resend), error translation (nothing SDK-shaped leaves this class).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private const int PageSize = 200;
    private const int MaxPlanPages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _userManager = userManager;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run("ListPlans", write: false, ct, async token =>
            (IReadOnlyList<SubscriptionPlanDto>)(await LoadPlansAsync(token)).Select(ToPlanDto).ToList());

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct) =>
        Run("Subscribe", write: true, ct, async token =>
        {
            var (userId, email) = await ResolveUserAsync(user);
            var handle = await RequirePlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(userId, email, token);

            var sub = await _converge.Once($"sub:{userId}:{handle}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Product?.Handle == handle && !IsTerminal(s)),
                async t =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // No card is captured by this API: bill by invoice (remittance) so signup needs no payment method.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, NoRetry, t);
                    return response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing system returned no subscription.");
                }, token);
            _logger.LogInformation("Subscribe ok user={UserId} subscription={SubscriptionId} plan={Plan}", userId, sub.Id, handle);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken ct) =>
        Run("ListMySubscriptions", write: false, ct, async token =>
        {
            var (userId, _) = await ResolveUserAsync(user);
            var customer = await FindCustomerAsync(userId, token);
            if (customer?.Id is not int customerId) return (IReadOnlyList<SubscriptionDto>)new List<SubscriptionDto>();
            return (await ListSubscriptionsAsync(customerId, token)).Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Run("Switch", write: true, ct, async token =>
        {
            var (userId, _) = await ResolveUserAsync(user);
            var handle = await RequirePlanAsync(planHandle, token);
            var customerId = await RequireOwnCustomerAsync(userId, token);
            await RequireOwnedAsync(customerId, subscriptionId, token);

            var sub = await _converge.Once($"switch:{userId}:{subscriptionId}:{handle}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Handle == handle),
                async t =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle }
                        }
                    }, NoRetry, t);
                    return response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing system returned no subscription.");
                }, token);
            _logger.LogInformation("Switch ok user={UserId} subscription={SubscriptionId} plan={Plan}", userId, subscriptionId, handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct) =>
        Run("Cancel", write: true, ct, async token =>
        {
            var (userId, _) = await ResolveUserAsync(user);
            var customerId = await RequireOwnCustomerAsync(userId, token);
            await RequireOwnedAsync(customerId, subscriptionId, token);

            var sub = await _converge.Once($"cancel:{userId}:{subscriptionId}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State is { } st && st == SubscriptionState.Canceled),
                async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId
                    }, NoRetry, t);
                    return response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing system returned no subscription.");
                }, token);
            _logger.LogInformation("Cancel ok user={UserId} subscription={SubscriptionId}", userId, subscriptionId);
            return ToDto(sub);
        });

    // ---- helpers ---------------------------------------------------------------------------

    private async Task<(string UserId, string Email)> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrWhiteSpace(name) ? null : await _userManager.FindByNameAsync(name);
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
            throw new SubscriptionException(SubscriptionFailure.Unauthorized, "Unknown user.");
        return (user.Id, user.Email ?? user.UserName ?? user.Id);
    }

    private async Task<List<Product>> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PageSize) return plans;
        }
        // Never hand back a truncated list: it is also the allow-list for subscribe/switch.
        throw new SubscriptionException(SubscriptionFailure.Unavailable, "Plan catalog is too large to read.");
    }

    private async Task<string> RequirePlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");
        var plans = await LoadPlansAsync(ct);
        var match = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        return match?.Handle ?? throw new SubscriptionException(SubscriptionFailure.BadRequest, "Unknown plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = response.Customer;
            return c?.Reference == userId ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userId, string email, CancellationToken ct)
    {
        var customer = await _converge.Once($"cust:{userId}",
            t => FindCustomerAsync(userId, t),
            async t =>
            {
                var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
                var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = userId,
                        }
                    }
                }, NoRetry, t);
                return response.Customer;
            }, ct);
        return customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing system returned no customer id.");
    }

    private async Task<int> RequireOwnCustomerAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userId, ct);
        return customer?.Id ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private async Task RequireOwnedAsync(int customerId, int subscriptionId, CancellationToken ct)
    {
        var subs = await ListSubscriptionsAsync(customerId, ct);
        if (subs.All(s => s.Id != subscriptionId))
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return response.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private static bool IsTerminal(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is { } c ? c / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents is { } c ? c / 100m : null,
        NextBillingDate = s.NextAssessmentAt,
    };

    /// <summary>Single boundary: whole-call budget + translation of every SDK failure into a caller-safe one.</summary>
    private async Task<T> Run<T>(string operation, bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        // A write runs on the budget alone so a hang-up never cuts it once the provider may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested || write)
        {
            _logger.LogWarning(ex, "{Operation} exceeded its {Budget}s budget", operation, CallBudget.TotalSeconds);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system did not answer in time. Please try again.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "{Operation}: billing system unreachable or timed out", operation);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unreachable. Please try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials missing or rejected", operation);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            var detail = Describe(ex);
            _logger.LogWarning(ex, "{Operation}: Maxio answered {Status} {Detail}", operation, (int)ex.StatusCode, detail);
            var status = (int)ex.StatusCode;
            throw status switch
            {
                401 or 403 => new SubscriptionException(SubscriptionFailure.Upstream, "The billing system is unavailable.", ex),
                429 => new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is busy. Please try again.", ex),
                422 => new SubscriptionException(SubscriptionFailure.Rejected, "The billing system rejected the request.", ex),
                >= 400 and < 500 when ex is not ResponseDeserializationException => new SubscriptionException(SubscriptionFailure.Rejected, "The billing system rejected the request.", ex),
                _ => new SubscriptionException(SubscriptionFailure.Upstream, "The billing system returned an unexpected answer.", ex),
            };
        }
    }

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> raw => SafeBody(raw.Error),
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null,
        _ => null,
    };

    private static string? SafeBody(RawError e)
    {
        try { var s = e.ReadAsString(); return s.Length > 500 ? s[..500] : s; } catch { return null; }
    }
}
