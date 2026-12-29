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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription capability on top of Maxio Advanced Billing (system of record). No local persistence:
/// the eShop user is linked to a Maxio customer through the customer's <c>reference</c> (the user's Id).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    // Writes are sent exactly once: the SDK must never resend them on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _users;
    private readonly Turns _turns;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        UserManager<ApplicationUser> users, Turns turns, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _users = users;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var (products, truncated) = await GuardAsync("ListPlans", () => ReadOfferedAsync(read.Token));
        return new PlanListDto(products.Select(ToPlan).ToList(), truncated);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");

        var user = await ResolveUserAsync(userName);
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        await EnsureOfferedAsync(planHandle, read.Token);

        return await _turns.TakeAsync("user:" + user.Id, async () =>
        {
            var customer = await EnsureCustomerAsync(user, budget.Token);

            var existing = await FindLiveAsync(customer.Id!.Value, planHandle, read.Token);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeat: user {UserId} already holds subscription {SubscriptionId} on {Plan}", user.Id, existing.Id, planHandle);
                return ToDto(existing);
            }

            try
            {
                var response = await GuardAsync("CreateSubscription", () => LogRefusal<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>("CreateSubscription", ex => ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null, () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customer.Id,
                                // No card is captured by this API: collect by invoice (remittance) so the signup
                                // is not blocked on a payment method.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    },
                    SendOnce, budget.Token)), isWrite: true);
                var created = response.Subscription
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned an unreadable answer.");
                _logger.LogInformation("Subscribed user {UserId} (customer {CustomerId}) to {Plan}: subscription {SubscriptionId}", user.Id, customer.Id, planHandle, created.Id);
                return ToDto(created);
            }
            catch (OutcomeUnknownException ex)
            {
                using var recon = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var found = await TryAsync(() => FindLiveAsync(customer.Id!.Value, planHandle, recon.Token));
                if (found is not null) return ToDto(found);
                throw ex.ToSubscriptionException();
            }
        }, ct);
    }

    public async Task<SubscriptionListDto> ListMineAsync(string userName, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        return await GuardAsync("ListMine", async () =>
        {
            var customer = await FindCustomerAsync(user.Id, read.Token);
            if (customer is null) return new SubscriptionListDto(Array.Empty<SubscriptionDto>(), false);

            var (subs, truncated) = await ListCustomerSubscriptionsAsync(customer.Id!.Value, read.Token);
            var offered = subs.Any(s => s.Product?.ProductFamily?.Handle is null) ? await ReadOfferedHandlesAsync(read.Token) : null;
            return new SubscriptionListDto(subs.Where(s => InFamily(s, offered)).Select(ToDto).ToList(), truncated);
        });
    }

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");

        var user = await ResolveUserAsync(userName);
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        await EnsureOfferedAsync(planHandle, read.Token);

        return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
        {
            var current = await LoadOwnedAsync(user, subscriptionId, read.Token);

            if (IsTerminal(current.State))
                throw new SubscriptionException(HttpStatusCode.Conflict, "This subscription is no longer active and cannot be switched.");
            if (current.Product?.Handle == planHandle)
                return ToDto(current); // already on the requested plan: that record is the answer

            try
            {
                var response = await GuardAsync("MigrateSubscriptionProduct", () => LogRefusal<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>("MigrateSubscriptionProduct", ex => ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null, () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = planHandle,
                                PreservePeriod = true, // prorate: never charge a full new period on a card-less subscription
                            },
                        },
                    },
                    SendOnce, budget.Token)), isWrite: true);
                var migrated = response.Subscription
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned an unreadable answer.");
                _logger.LogInformation("Switched subscription {SubscriptionId} of user {UserId} to {Plan}", subscriptionId, user.Id, planHandle);
                return ToDto(migrated);
            }
            catch (OutcomeUnknownException ex)
            {
                var after = await TryAsync(() => ReadSubscriptionAsync(subscriptionId, CancellationToken.None));
                if (after is not null && !IsTerminal(after.State) && after.Product?.Handle == planHandle) return ToDto(after);
                throw ex.ToSubscriptionException();
            }
        }, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        using var budget = new CancellationTokenSource(Budget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
        {
            var current = await LoadOwnedAsync(user, subscriptionId, read.Token);
            if (current.State == SubscriptionState.Canceled)
                return ToDto(current); // already in the requested state

            try
            {
                var response = await GuardAsync("CancelSubscription", () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    SendOnce, budget.Token), isWrite: true);
                var canceled = response.Subscription
                    ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned an unreadable answer.");
                _logger.LogInformation("Canceled subscription {SubscriptionId} of user {UserId}", subscriptionId, user.Id);
                return ToDto(canceled);
            }
            catch (OutcomeUnknownException ex)
            {
                var after = await TryAsync(() => ReadSubscriptionAsync(subscriptionId, CancellationToken.None));
                if (after?.State == SubscriptionState.Canceled) return ToDto(after);
                throw ex.ToSubscriptionException();
            }
            catch (SubscriptionException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A refusal may say "already canceled": the read decides.
                var after = await TryAsync(() => ReadSubscriptionAsync(subscriptionId, CancellationToken.None));
                if (after?.State == SubscriptionState.Canceled) return ToDto(after);
                throw;
            }
        }, ct);
    }

    // ---------------------------------------------------------------- identity & customer

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(HttpStatusCode.Unauthorized, "Unknown user.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var customer = response.Customer;
            return customer is { Id: not null } && customer.Reference == reference ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken writeCt)
    {
        var found = await GuardAsync("ReadCustomerByReference", () => FindCustomerAsync(user.Id, writeCt));
        if (found is not null) return found;

        var email = user.Email ?? user.UserName ?? user.Id;
        var first = (user.UserName ?? email).Split('@')[0];
        try
        {
            var response = await GuardAsync("CreateCustomer", () => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "eShopOnWeb",
                            Email = email,
                            Reference = user.Id,
                        },
                    },
                },
                SendOnce, writeCt), isWrite: true);
            var created = response.Customer;
            if (created?.Id is null)
                throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned an unreadable answer.");
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}", created.Id, user.Id);
            return created;
        }
        catch (Exception ex) when (ex is OutcomeUnknownException || (ex is SubscriptionException { StatusCode: HttpStatusCode.UnprocessableEntity }))
        {
            // dropped connection, or a refusal that may say "this reference exists": the read decides.
            var again = await TryAsync(() => FindCustomerAsync(user.Id, CancellationToken.None));
            if (again is not null) return again;
            throw ex is OutcomeUnknownException u ? u.ToSubscriptionException() : ex;
        }
    }

    // ---------------------------------------------------------------- offered set

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedAsync(CancellationToken ct)
    {
        var products = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
            products.AddRange(batch.Select(b => b.Product).Where(p => p is { Handle: not null, ArchivedAt: null })!);
            if (batch.Count < PageSize) return (products, false);
        }
        return (products, true);
    }

    private async Task<HashSet<string>> ReadOfferedHandlesAsync(CancellationToken ct)
    {
        var (products, truncated) = await ReadOfferedAsync(ct);
        if (truncated) throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "The plan catalog is temporarily unavailable.");
        return products.Select(p => p.Handle!).ToHashSet(StringComparer.Ordinal);
    }

    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var offered = await GuardAsync("ListPlans", () => ReadOfferedHandlesAsync(ct));
        if (!offered.Contains(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "That plan is not offered.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<(List<Subscription> Subs, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private async Task<Subscription?> FindLiveAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subs, truncated) = await GuardAsync("ListSubscriptions", () => ListCustomerSubscriptionsAsync(customerId, ct));
        var match = subs.FirstOrDefault(s => !IsTerminal(s.State) && s.Product?.Handle == planHandle && InFamily(s, null));
        if (match is null && truncated)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Subscriptions are temporarily unavailable.");
        return match;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads a subscription and proves it belongs to the caller's customer and the configured family; otherwise "not found".</summary>
    private async Task<Subscription> LoadOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        var sub = await GuardAsync("ReadSubscription", () => ReadSubscriptionAsync(subscriptionId, ct));
        if (sub is null) throw notFound;
        var customer = await GuardAsync("ReadCustomerByReference", () => FindCustomerAsync(user.Id, ct));
        if (customer is null || sub.Customer?.Id != customer.Id) throw notFound;
        var offered = sub.Product?.ProductFamily?.Handle is null ? await GuardAsync("ListPlans", () => ReadOfferedHandlesAsync(ct)) : null;
        if (!InFamily(sub, offered)) throw notFound;
        return sub;
    }

    private bool InFamily(Subscription s, HashSet<string>? offered)
    {
        var family = s.Product?.ProductFamily?.Handle;
        if (family is not null) return family == _settings.ProductFamilyHandle;
        return offered is not null && s.Product?.Handle is { } h && offered.Contains(h);
    }

    // ---------------------------------------------------------------- mapping

    private static bool IsTerminal(SubscriptionState? state) =>
        state == SubscriptionState.Canceled || state == SubscriptionState.Expired
        || state == SubscriptionState.FailedToCreate || state == SubscriptionState.TrialEnded;

    private static PlanDto ToPlan(Product p) => new(
        p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m, "USD",
        p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var state = s.State?.Value ?? "unknown";
        return new SubscriptionDto(
            s.Id ?? 0,
            s.Product?.Handle,
            s.Product?.Name,
            (s.ProductPriceInCents ?? s.Product?.PriceInCents) is { } cents ? cents / 100m : null,
            state,
            s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            IsTerminal(s.State) ? null : s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    // ---------------------------------------------------------------- error boundary

    private sealed class OutcomeUnknownException : Exception
    {
        public OutcomeUnknownException(Exception inner) : base("outcome unknown", inner) { }

        public SubscriptionException ToSubscriptionException() =>
            new(HttpStatusCode.GatewayTimeout, "The billing provider did not answer; the outcome is unknown. Check your subscriptions before retrying.", InnerException);
    }

    // Maxio's refusal text is logged for operators (never returned to callers).
    private async Task<T> LogRefusal<T, TError>(string operation, Func<ApiException<TError>, IReadOnlyList<string>?> errors, Func<Task<T>> call)
        where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            _logger.LogWarning("{Operation} refused ({Status}): {Errors}", operation, (int)ex.StatusCode, string.Join("; ", errors(ex) ?? []));
            throw;
        }
    }

    private async Task<T?> TryAsync<T>(Func<Task<T?>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reconciliation read failed");
            return default;
        }
    }

    private async Task<T> GuardAsync<T>(string operation, Func<Task<T>> call, bool isWrite = false)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (OutcomeUnknownException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "{Operation}: unreadable Maxio response (status {Status})", operation, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300 && isWrite) throw new OutcomeUnknownException(ex);
            throw Map(ex.StatusCode, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("{Operation}: Maxio answered {Status}", operation, (int)ex.StatusCode);
            throw Map(ex.StatusCode, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "{Operation}: Maxio unreachable or timed out", operation);
            if (isWrite) throw new OutcomeUnknownException(ex);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials missing or not applicable", operation);
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (isWrite)
        {
            // the write's own budget ran out after we may have sent it
            throw new OutcomeUnknownException(new TimeoutException());
        }
    }

    private static SubscriptionException Map(HttpStatusCode status, Exception inner)
    {
        var code = (int)status;
        return code switch
        {
            401 or 403 or 429 => new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider is unavailable.", inner),
            404 => new SubscriptionException(HttpStatusCode.NotFound, "Not found.", inner),
            409 or 422 => new SubscriptionException(HttpStatusCode.UnprocessableEntity, "The billing provider refused the request.", inner),
            >= 400 and < 500 => new SubscriptionException(HttpStatusCode.BadRequest, "The billing provider rejected the request.", inner),
            _ => new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider failed.", inner),
        };
    }
}
