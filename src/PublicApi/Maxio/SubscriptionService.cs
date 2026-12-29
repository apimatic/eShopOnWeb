using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioCustomer = MaxioAdvancedBilling.Models.Customer;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The only class that talks to Maxio. Maxio is the system of record: nothing is stored locally;
/// the eShopOnWeb user id is the Maxio customer reference.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    // Whole-request budget (the SDK's own Timeout is per attempt).
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _users = users;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------

    public Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Guard(async () =>
        {
            using var cts = Read(ct);
            var plans = await LoadPlansAsync(cts.Token);
            return (IReadOnlyList<PlanDto>)plans.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle, CancellationToken ct) =>
        Guard(async () =>
        {
            var plan = RequirePlanHandle(planHandle);
            var user = await ResolveUserAsync(caller);
            // writes run on the budget alone so a client hang-up never cuts a write Maxio is carrying out
            using var cts = new CancellationTokenSource(Budget);
            await RequirePlanAsync(plan, cts.Token);

            var customer = await EnsureCustomerAsync(user, cts.Token);
            var key = $"subscribe:{user.Id}:{plan}";
            var sub = await _converge.Once(key,
                async t => (await ListOwnSubscriptionsAsync(customer.Id!.Value, user.Id, t))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, plan, StringComparison.Ordinal)),
                async t =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan,
                                    CustomerId = customer.Id,
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: t);
                    return Required(response.Subscription);
                }, cts.Token);

            _logger.LogInformation("Subscribe: user {UserId} subscription {SubscriptionId} plan {Plan} state {State}",
                user.Id, sub.Id, plan, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken ct) =>
        Guard(async () =>
        {
            var user = await ResolveUserAsync(caller);
            using var cts = Read(ct);
            var customer = await FindCustomerAsync(user.Id, cts.Token);
            if (customer?.Id is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListOwnSubscriptionsAsync(customer.Id.Value, user.Id, cts.Token);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard(async () =>
        {
            var plan = RequirePlanHandle(planHandle);
            var user = await ResolveUserAsync(caller);
            using var cts = new CancellationTokenSource(Budget);
            await RequirePlanAsync(plan, cts.Token);
            var current = await ReadOwnedAsync(subscriptionId, user.Id, cts.Token);
            if (!IsLive(current))
                throw new SubscriptionException(422, "This subscription is no longer active and cannot change plan.");

            var sub = await _converge.Once($"switch:{subscriptionId}:{plan}",
                async t =>
                {
                    var s = await ReadOwnedAsync(subscriptionId, user.Id, t);
                    return IsLive(s) && string.Equals(s.Product?.Handle, plan, StringComparison.Ordinal) ? s : null;
                },
                async t =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan },
                            },
                        }, cancellationToken: t);
                    return Required(response.Subscription);
                }, cts.Token);

            _logger.LogInformation("Switch: user {UserId} subscription {SubscriptionId} now on {Plan}", user.Id, sub.Id, plan);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId, CancellationToken ct) =>
        Guard(async () =>
        {
            var user = await ResolveUserAsync(caller);
            using var cts = new CancellationTokenSource(Budget);
            await ReadOwnedAsync(subscriptionId, user.Id, cts.Token); // ownership before any write

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadOwnedAsync(subscriptionId, user.Id, t);
                    return IsCanceled(s) ? s : null;
                },
                async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, cancellationToken: t);
                    return Required(response.Subscription);
                }, cts.Token);

            _logger.LogInformation("Cancel: user {UserId} subscription {SubscriptionId} state {State}", user.Id, sub.Id, sub.State?.Value);
            return ToDto(sub);
        });

    // ---- Maxio reads -------------------------------------------------------------------------

    private async Task<List<Product>> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = family,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (batch.Count < PlansPerPage) return plans;
        }
        // never hand back a possibly incomplete plan set
        throw new SubscriptionException(502, "The plan catalog could not be read completely.");
    }

    private async Task RequirePlanAsync(string plan, CancellationToken ct)
    {
        var plans = await LoadPlansAsync(ct);
        if (!plans.Any(p => string.Equals(p.Handle, plan, StringComparison.Ordinal)))
            throw new SubscriptionException(400, $"'{plan}' is not an available subscription plan.");
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct) =>
        _converge.Once($"customer:{user.Id}",
            t => FindCustomerAsync(user.Id, t),
            async t =>
            {
                var email = user.Email ?? user.UserName ?? user.Id;
                var local = email.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "eShopOnWeb",
                                Email = email,
                                Reference = user.Id,
                            },
                        },
                    }, cancellationToken: t);
                return created.Customer;
            }, ct);

    private async Task<List<MaxioSubscription>> ListOwnSubscriptionsAsync(int customerId, string userId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return all.Select(r => r.Subscription).OfType<MaxioSubscription>()
            .Where(s => IsOwnedAndInFamily(s, userId)).ToList();
    }

    /// <summary>Reads a subscription; one that is not the caller's (or not in our family) is a 404.</summary>
    private async Task<MaxioSubscription> ReadOwnedAsync(int subscriptionId, string userId, CancellationToken ct)
    {
        MaxioSubscription? sub;
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            sub = r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            sub = null;
        }
        if (sub is null || !IsOwnedAndInFamily(sub, userId))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    // ---- helpers -----------------------------------------------------------------------------

    private bool IsOwnedAndInFamily(MaxioSubscription s, string userId) =>
        string.Equals(s.Customer?.Reference, userId, StringComparison.Ordinal)
        && string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private static bool IsCanceled(MaxioSubscription s) => s.State is { } st && st.Is("canceled");

    private static bool IsLive(MaxioSubscription s) =>
        s.State is null || !(s.State.Is("canceled") || s.State.Is("expired") || s.State.Is("failed_to_create"));

    private static MaxioSubscription Required(MaxioSubscription? s) =>
        s ?? throw new SubscriptionException(502, "The billing system returned an unexpected response.");

    private static string RequirePlanHandle(string? planHandle) =>
        string.IsNullOrWhiteSpace(planHandle)
            ? throw new SubscriptionException(400, "planHandle is required.")
            : planHandle.Trim();

    private static PlanDto ToDto(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(MaxioSubscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? string.Empty,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        State = s.State?.Value ?? string.Empty,
        NextBillingDate = s.NextAssessmentAt,
    };

    private static CancellationTokenSource Read(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>The caller's identity is the JWT's name claim; the user id is the Maxio customer reference.</summary>
    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal caller)
    {
        var name = caller.Identity?.Name ?? caller.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    // ---- one failure ladder for every call ---------------------------------------------------

    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var l) ? l.Errors : null);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Rejected(ex, ex.Error.TryGetErrorListResponseModel(out var l) ? l.Errors : null);
        }
        catch (ApiException ex)
        {
            throw Rejected(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time. Check your subscriptions before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing system is unreachable. Check your subscriptions before retrying.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }

    private SubscriptionException Rejected(ApiException ex, IReadOnlyList<string>? details)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Method} answered {Status}: {Details}", ex.Method, status, details is null ? "-" : string.Join("; ", details));
        return status switch
        {
            404 => new SubscriptionException(404, "Not found.", ex),
            422 => new SubscriptionException(422,
                details is { Count: > 0 } ? string.Join(" ", details) : "The billing system rejected the request.", ex),
            // 401/403/429/5xx/unmapped: our credentials, our quota, or the provider - not the caller's fault
            429 => new SubscriptionException(503, "The billing system is busy; try again shortly.", ex),
            _ => new SubscriptionException(502, "The billing system is unavailable.", ex),
        };
    }
}
