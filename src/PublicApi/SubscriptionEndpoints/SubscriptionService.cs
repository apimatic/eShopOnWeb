using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<List<SubscriptionDto>> ListMineAsync(ClaimsPrincipal user, CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool AlreadyApplied)> CancelAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The single home of every Maxio call: call budget, write-once options, ownership checks and
/// translation of SDK failures into caller-safe <see cref="SubscriptionException"/>s.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;      // provider maximum
    private const int MaxPages = 10;      // backstop for the plan list
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Every write passes this so the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionTurns _turns;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, SubscriptionTurns turns, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
        => Bounded(write: false, ct, async token =>
        {
            var (products, truncated) = await ReadOfferedProductsAsync(token);
            return (products.Select(ToPlan).ToList(), truncated);
        });

    // ---------------------------------------------------------------- read mine

    public Task<List<SubscriptionDto>> ListMineAsync(ClaimsPrincipal user, CancellationToken ct)
        => Bounded(write: false, ct, async token =>
        {
            var reference = CustomerReference(user);
            var customerId = await FindCustomerIdAsync(reference, token);
            if (customerId is null) return new List<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId.Value, token);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SubscribeAsync(
        ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var reference = CustomerReference(user);

        return Bounded(write: true, ct, token => _turns.Take(reference, async () =>
        {
            await RequireOfferedAsync(planHandle, token);

            var customerId = await FindCustomerIdAsync(reference, token)
                             ?? await CreateCustomerAsync(user, reference, token);

            // Repeat read: a live subscription on this plan is the answer to a double-click.
            var existing = (await ListSubscriptionsAsync(customerId, token))
                .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
            if (existing is not null)
            {
                _logger.LogWarning("Subscribe repeat matched existing subscription {SubscriptionId}", existing.Id);
                return (ToDto(existing), true);
            }

            var created = await Write(() => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            // No card is captured: invoice-based (remittance) collection needs no payment method.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, requestOptions: SendOnce, cancellationToken: token));

            return (ToDto(RequireSubscription(created)), false);
        }, token));
    }

    // ---------------------------------------------------------------- switch

    public Task<(SubscriptionDto Subscription, bool AlreadyApplied)> SwitchAsync(
        ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var reference = CustomerReference(user);

        return Bounded(write: true, ct, token => _turns.Take(reference, async () =>
        {
            await RequireOfferedAsync(planHandle, token);
            var owned = await RequireOwnedAsync(reference, subscriptionId, token);

            if (IsLive(owned) && string.Equals(owned.Product?.Handle, planHandle, StringComparison.Ordinal))
                return (ToDto(owned), true);
            if (!IsLive(owned))
                throw new SubscriptionException(409, "Only an active subscription can be switched to another plan.");

            var migrated = await Write(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                    },
                }, requestOptions: SendOnce, cancellationToken: token));

            return (ToDto(RequireSubscription(migrated)), false);
        }, token));
    }

    // ---------------------------------------------------------------- cancel

    public Task<(SubscriptionDto Subscription, bool AlreadyApplied)> CancelAsync(
        ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var reference = CustomerReference(user);

        return Bounded(write: true, ct, token => _turns.Take(reference, async () =>
        {
            var owned = await RequireOwnedAsync(reference, subscriptionId, token);
            if (owned.State == SubscriptionState.Canceled)
                return (ToDto(owned), true);

            var canceled = await Write(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, requestOptions: SendOnce, cancellationToken: token));

            return (ToDto(RequireSubscription(canceled)), false);
        }, token));
    }

    // ---------------------------------------------------------------- Maxio reads/writes

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> items = await Read(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct));

            all.AddRange(items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (items.Count < PerPage) break;
            if (page >= MaxPages)
            {
                truncated = true;
                _logger.LogWarning("Plan list truncated at {MaxPages} pages", MaxPages);
                break;
            }
        }
        return (all, truncated);
    }

    private async Task RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ReadOfferedProductsAsync(ct);
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (truncated)
            throw new SubscriptionException(503, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(400, "Unknown plan handle: it is not offered.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Read(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), translate: false);
            return response.Customer.Id
                   ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.", inner: null);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        {
            throw Translate(ex, write: false);
        }
    }

    private async Task<int> CreateCustomerAsync(ClaimsPrincipal user, string reference, CancellationToken ct)
    {
        var name = user.Identity?.Name!;
        var appUser = await _userManager.FindByNameAsync(name)
                      ?? throw new SubscriptionException(401, "User not found.");
        var email = appUser.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(422, "The account has no e-mail address, which billing requires.");
        var local = email.Split('@')[0];

        var created = await Write(() => _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference,
                    },
                },
            }, requestOptions: SendOnce, cancellationToken: ct));
        return created.Customer.Id
               ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.", true);
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        IReadOnlyList<SubscriptionResponse> items = await Read(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return items.Select(i => i.Subscription).Where(s => s is not null).ToList()!;
    }

    /// <summary>Ownership: the id must be among the caller's own subscriptions. Absent = 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(reference, ct);
        if (customerId is not null)
        {
            var match = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (match is not null) return match;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- helpers

    private static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new SubscriptionException(401, "Unauthenticated.");
        return "eshop-user:" + name;
    }

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static Subscription RequireSubscription(SubscriptionResponse r)
        => r.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.", true);

    private static SubscriptionPlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is null ? null : p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
    };

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.ToString(),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents is null ? null : cents / 100m,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    private async Task<T> Read<T>(Func<Task<T>> call, bool translate = true)
    {
        if (!translate) return await call();
        try { return await call(); }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        { throw Translate(ex, write: false); }
    }

    private async Task<T> Write<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not SubscriptionException and not OperationCanceledException)
        { throw Translate(ex, write: true); }
    }

    /// <summary>
    /// One call budget per request. A read also stops when the client hangs up; a write runs on the
    /// budget alone so a hang-up can never cut it after Maxio may have acted.
    /// </summary>
    private async Task<T> Bounded<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested || write)
        {
            throw new SubscriptionException(504, write
                ? "The billing provider did not answer in time; the outcome is unknown. Repeat the request to check."
                : "The billing provider did not answer in time.", write);
        }
    }

    private SubscriptionException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning("Billing provider answered HTTP {Status} for {Method}", status, api.Method);
                if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                    return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", write, ex);
                if (status is 401 or 403)
                {
                    _logger.LogError(ex, "Billing provider rejected OUR credentials (HTTP {Status})", status);
                    return new SubscriptionException(502, "The billing provider is unavailable.", write, ex);
                }
                if (status == 429)
                    return new SubscriptionException(503, "The billing provider is busy; try again shortly.", write, ex);
                if (status is >= 400 and < 500)
                    return new SubscriptionException(status, detail ?? $"The billing provider refused the request (HTTP {status}).", false, ex);
                _logger.LogError(ex, "Billing provider failure (HTTP {Status})", status);
                return new SubscriptionException(502, write
                    ? "The billing provider failed; the outcome is unknown. Repeat the request to check."
                    : "The billing provider failed.", write, ex);
            }
            case SdkTimeoutException:
                _logger.LogError(ex, "Billing provider timeout");
                return new SubscriptionException(504, write
                    ? "The billing provider did not answer in time; the outcome is unknown. Repeat the request to check."
                    : "The billing provider did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Billing provider unreachable");
                return new SubscriptionException(502, write
                    ? "The billing provider could not be reached; the outcome is unknown. Repeat the request to check."
                    : "The billing provider could not be reached.", write, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Billing credentials missing or unusable");
                return new SubscriptionException(502, "The billing provider is unavailable.", false, ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionException(502, "The billing provider is unavailable.", write, ex);
        }
    }

    /// <summary>The provider's own refusal text where its typed body has one; never a raw body.</summary>
    private static string? Detail(ApiException ex)
    {
        IReadOnlyList<string>? errors = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m): errors = m.Errors; break;
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var u):
                if (u.TryGetErrorListResponseModel(out var l)) errors = l.Errors;
                break;
        }
        return errors is { Count: > 0 } ? string.Join("; ", errors.Take(3)) : null;
    }
}
