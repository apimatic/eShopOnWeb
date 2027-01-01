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
    Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userId, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userId, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userId, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio is the system of record: the eShop user is the Maxio customer <c>reference</c>; nothing is stored locally.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private static readonly SubscriptionState[] LiveStates =
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure,
        SubscriptionState.Paused, SubscriptionState.Unpaid, SubscriptionState.OnHold, SubscriptionState.Suspended,
        SubscriptionState.Pending, SubscriptionState.Assessing, SubscriptionState.AwaitingSignup,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge, IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _options = options.Value;
        _users = users;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------------

    public Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct) =>
        Guard("list-plans", write: false, ct, async token =>
        {
            var (plans, truncated) = await ReadPlansAsync(token);
            return new SubscriptionPlansResponse(plans.Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(string userId, string? planHandle, CancellationToken ct) =>
        Guard("subscribe", write: true, ct, async token =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(userId, token);
            var handle = plan.Handle!;

            var created = await _converge.Once($"subscribe:{userId}:{handle}",
                async t => (await ListSubscriptionsAsync(customerId, t))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)),
                async t => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            Reference = $"{userId}:{handle}",
                            // No card capture in this flow: invoice-style collection, so no payment profile is required.
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                        },
                    },
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(502, "The billing provider returned an empty subscription."),
                token);

            _logger.LogInformation("Subscribe settled: subscription {SubscriptionId} on {Plan} is {State}",
                created.Id, handle, created.State?.Value);
            return ToDto(created);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>("my-subscriptions", write: false, ct, async token =>
        {
            var customerId = await FindCustomerIdAsync(userId, token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();
            return (await ListSubscriptionsAsync(customerId.Value, token)).Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(string userId, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Guard("switch", write: true, ct, async token =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, token);
            var handle = plan.Handle!;
            var owned = await RequireOwnedAsync(userId, subscriptionId, token);
            if (!IsLive(owned))
                throw new SubscriptionException(422, "The subscription is not active and cannot change plan.");

            var moved = await _converge.Once($"switch:{userId}:{subscriptionId}:{handle}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return current is not null && IsLive(current)
                        && string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal) ? current : null;
                },
                async t => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true },
                    },
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(502, "The billing provider returned an empty subscription."),
                token);

            _logger.LogInformation("Switch settled: subscription {SubscriptionId} now on {Plan}", subscriptionId, handle);
            return ToDto(moved);
        });

    public Task<SubscriptionDto> CancelAsync(string userId, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", write: true, ct, async token =>
        {
            await RequireOwnedAsync(userId, subscriptionId, token);

            var canceled = await _converge.Once($"cancel:{userId}:{subscriptionId}",
                async t =>
                {
                    var current = await ReadSubscriptionAsync(subscriptionId, t);
                    return current is not null && current.State == SubscriptionState.Canceled ? current : null;
                },
                async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                }, cancellationToken: t)).Subscription
                    ?? throw new SubscriptionException(502, "The billing provider returned an empty subscription."),
                token);

            _logger.LogInformation("Cancel settled: subscription {SubscriptionId} is {State}", subscriptionId, canceled.State?.Value);
            return ToDto(canceled);
        });

    // ---- plans -------------------------------------------------------------------------------------------

    private async Task<(List<Product> Plans, bool Truncated)> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            plans.AddRange(items.Select(i => i.Product)
                .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null));
            if (items.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    // The application only offers what the family listing returns; any supplied handle must match exactly.
    private async Task<Product> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var (plans, truncated) = await ReadPlansAsync(ct);
        if (truncated) throw new SubscriptionException(502, "The plan catalog is too large to validate.");
        return plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new SubscriptionException(400, "Unknown plan handle.");
    }

    // ---- customers ---------------------------------------------------------------------------------------

    private async Task<int?> FindCustomerIdAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = response.Customer;
            return string.Equals(c.Reference, userId, StringComparison.OrdinalIgnoreCase) ? c.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userId, CancellationToken ct)
    {
        var customer = await _converge.Once($"customer:{userId}",
            async t => await FindCustomerIdAsync(userId, t) is { } id ? new CustomerRef(id) : null,
            async t =>
            {
                var email = (await _users.FindByNameAsync(userId))?.Email ?? userId;
                var local = userId.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = userId,
                        },
                    },
                }, cancellationToken: t);
                return new CustomerRef(created.Customer.Id
                    ?? throw new SubscriptionException(502, "The billing provider returned a customer without an id."));
            }, ct);
        return customer.Id;
    }

    private sealed record CustomerRef(int Id);

    // ---- subscriptions -----------------------------------------------------------------------------------

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return items.Select(i => i.Subscription).Where(s => s?.Id is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // Ownership: the id must be one of the caller's own customer's subscriptions. Anything else is a 404.
    private async Task<Subscription> RequireOwnedAsync(string userId, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(userId, ct);
        if (customerId is not null)
        {
            var owned = (await ListSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null) return owned;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsLive(Subscription s) => s.State is { } st && LiveStates.Any(l => l == st);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.ProductPriceInCents / 100m,
        s.State?.Value ?? "unknown",
        s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
        IsLive(s) ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
        s.CanceledAt);

    private static SubscriptionPlanDto ToDto(Product p) => new(
        p.Handle!, p.Name, p.PriceInCents, p.PriceInCents / 100m, p.Interval, p.IntervalUnit?.Value);

    // ---- boundary: budget + one error ladder -------------------------------------------------------------

    private async Task<T> Guard<T>(string op, bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        // Writes run on the budget alone so a hang-up never cuts one the provider may already be carrying out.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && !write)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("{Operation} exceeded its {Budget}s budget", op, Budget.TotalSeconds);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(op, ex);
        }
        finally
        {
            _logger.LogDebug("{Operation} took {Elapsed}", op, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
    }

    private SubscriptionException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException d:
                _logger.LogError(d, "{Operation}: unreadable provider response (HTTP {Status})", op, (int)d.StatusCode);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("{Operation}: provider answered HTTP {Status}: {Detail}", op, status, string.Join("; ", Messages(api)));
                if (status is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", ex);
                if (status == 429) return new SubscriptionException(503, "Billing provider is busy, try again shortly.", ex);
                if (status is 400 or 422)
                {
                    var msgs = Messages(api);
                    return new SubscriptionException(422, msgs.Count > 0 ? string.Join("; ", msgs) : "The billing provider rejected the request.", ex);
                }
                if (status == 409) return new SubscriptionException(409, "The billing provider rejected the request as a conflict.", ex);
                return new SubscriptionException(502, "Billing provider error.", ex);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "{Operation}: provider timed out", op);
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "{Operation}: provider unreachable", op);
                return new SubscriptionException(503, "The billing provider is unreachable.", ex);
            default: // AuthSchemeException and anything else the SDK raises
                _logger.LogError(ex, "{Operation}: billing provider configuration problem", op);
                return new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
    }

    private static IReadOnlyList<string> Messages(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l) => l.Errors,
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l) => l.Errors,
        _ => Array.Empty<string>(),
    };
}
