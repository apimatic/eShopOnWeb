using System;
using System.Collections.Generic;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts the Maxio SDK: plans, customer-per-user, subscribe / list / switch / cancel.
/// Maxio is the system of record; nothing is stored locally.
/// </summary>
public class SubscriptionService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;

    // Fixed set of locks (hashed by customer reference): serialises one user's writes
    // in this process without any per-user state.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly RequestOptions SingleSend = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await LoadPlansAsync(ct);
        return new PlanListDto { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
    }

    private async Task<(List<Product> Plans, bool Truncated)> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var current = page;
            var batch = await ReadAsync(c => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = current,
                    PerPage = PlanPageSize,
                }, cancellationToken: c), ct);

            plans.AddRange(batch.Select(b => b.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (batch.Count < PlanPageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> GetOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, _) = await LoadPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
            ?? throw new SubscriptionFailure(422, $"Unknown plan '{handle}'.");
    }

    // ---------------------------------------------------------------- reads

    public async Task<SubscriptionListDto> ListMineAsync(string userName, CancellationToken ct)
    {
        var who = await ResolveUserAsync(userName);
        var customerId = await FindCustomerIdAsync(who.Reference, ct);
        if (customerId is null) return new SubscriptionListDto();
        var subs = await LoadOwnedAsync(customerId.Value, ct);
        return new SubscriptionListDto { Subscriptions = subs.Select(ToDto).ToList() };
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionFailure(400, "planHandle is required.");

        var plan = await GetOfferedPlanAsync(planHandle, ct);
        var who = await ResolveUserAsync(userName);

        using var _ = await LockAsync(who.Reference, ct);

        var customerId = await EnsureCustomerAsync(who, ct);

        var held = await LoadOwnedAsync(customerId, ct);
        var existing = held.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == plan.Handle);
        if (existing is not null) return (ToDto(existing), false);

        try
        {
            var created = await WriteAsync(c => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod),
                        },
                    },
                }, SingleSend, c));

            var sub = created.Subscription ?? throw new SubscriptionFailure(503, "Billing returned no subscription; please check your subscriptions.");
            _logger.LogInformation("Subscription {SubscriptionId} created on plan {Plan}", sub.Id, plan.Handle);
            return (ToDto(sub), true);
        }
        catch (AmbiguousWriteException)
        {
            var after = await LoadOwnedAsync(customerId, ct);
            var landed = after.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == plan.Handle
                                                   && !held.Any(h => h.Id == s.Id));
            if (landed is not null)
            {
                _logger.LogWarning("Subscribe outcome was unknown; reconciled to subscription {SubscriptionId}", landed.Id);
                return (ToDto(landed), true);
            }
            throw new SubscriptionFailure(503, "Billing did not confirm the subscription. Please check your subscriptions and retry.");
        }
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionFailure(400, "planHandle is required.");

        var plan = await GetOfferedPlanAsync(planHandle, ct);
        var who = await ResolveUserAsync(userName);

        using var _ = await LockAsync(who.Reference, ct);

        var (customerId, sub) = await GetOwnedAsync(who, subscriptionId, ct);

        if (sub.Product?.Handle == plan.Handle && IsLive(sub)) return ToDto(sub);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new SubscriptionFailure(409, "Subscription is not active and cannot be switched.");

        try
        {
            var migrated = await WriteAsync(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, SingleSend, c));

            var updated = migrated.Subscription ?? throw new SubscriptionFailure(503, "Billing returned no subscription; please check your subscriptions.");
            _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, plan.Handle);
            return ToDto(updated);
        }
        catch (AmbiguousWriteException)
        {
            var after = (await LoadOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (after is not null && IsLive(after) && after.Product?.Handle == plan.Handle)
            {
                _logger.LogWarning("Switch outcome was unknown; reconciled for subscription {SubscriptionId}", subscriptionId);
                return ToDto(after);
            }
            throw new SubscriptionFailure(503, "Billing did not confirm the plan change. Please check your subscriptions and retry.");
        }
    }

    // ---------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var who = await ResolveUserAsync(userName);

        using var _ = await LockAsync(who.Reference, ct);

        var (customerId, sub) = await GetOwnedAsync(who, subscriptionId, ct);
        if (sub.State == SubscriptionState.Canceled) return ToDto(sub);

        try
        {
            var canceled = await WriteAsync(c => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SingleSend, c));
            var result = canceled.Subscription ?? throw new SubscriptionFailure(503, "Billing returned no subscription; please check your subscriptions.");
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(result);
        }
        catch (SubscriptionFailure ex) when (ex.Status == 422)
        {
            // Maybe it was canceled meanwhile: a re-read settles it.
            var after = (await LoadOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (after is not null && after.State == SubscriptionState.Canceled) return ToDto(after);
            throw;
        }
        catch (AmbiguousWriteException)
        {
            var after = (await LoadOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (after is not null && after.State == SubscriptionState.Canceled)
            {
                _logger.LogWarning("Cancel outcome was unknown; reconciled for subscription {SubscriptionId}", subscriptionId);
                return ToDto(after);
            }
            throw new SubscriptionFailure(503, "Billing did not confirm the cancellation. Please check your subscriptions and retry.");
        }
    }

    // ---------------------------------------------------------------- customer / ownership

    private record UserIdentity(string Reference, string Email, string FirstName, string LastName);

    private async Task<UserIdentity> ResolveUserAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new SubscriptionFailure(401, "Unknown user.");
        var email = !string.IsNullOrWhiteSpace(user.Email) ? user.Email! : userName;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(parts[^1]) : "eShopOnWeb";
        return new UserIdentity("eshop-user-" + user.Id, email, first, last);
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await ReadAsync(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c), ct);
            return found.Customer?.Id;
        }
        catch (SubscriptionFailure ex) when (ex.ProviderStatus == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(UserIdentity who, CancellationToken ct)
    {
        var id = await FindCustomerIdAsync(who.Reference, ct);
        if (id is not null) return id.Value;

        try
        {
            var created = await WriteAsync(c => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = who.FirstName,
                            LastName = who.LastName,
                            Email = who.Email,
                            Reference = who.Reference,
                        },
                    },
                }, SingleSend, c));
            if (created.Customer?.Id is int newId) return newId;
        }
        catch (Exception ex) when (ex is AmbiguousWriteException || (ex is SubscriptionFailure sf && sf.Status == 422))
        {
            // Possibly created already (or raced): find again.
        }

        return await FindCustomerIdAsync(who.Reference, ct)
               ?? throw new SubscriptionFailure(503, "Billing could not set up your customer record. Please retry.");
    }

    private async Task<List<Subscription>> LoadOwnedAsync(int customerId, CancellationToken ct)
    {
        var all = await ReadAsync(c => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
        return all.Select(r => r.Subscription)
            .Where(s => s is not null && s.Id is not null && s.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle)
            .ToList()!;
    }

    private async Task<(int CustomerId, Subscription Sub)> GetOwnedAsync(UserIdentity who, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(who.Reference, ct)
                         ?? throw new SubscriptionFailure(404, "Subscription not found.");
        var sub = (await LoadOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId)
                  ?? throw new SubscriptionFailure(404, "Subscription not found.");
        return (customerId, sub);
    }

    // ---------------------------------------------------------------- helpers

    private static CollectionMethod? CollectionMethodFor(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "remittance" => CollectionMethod.Remittance,
        "invoice" => CollectionMethod.Invoice,
        "automatic" => CollectionMethod.Automatic,
        "prepaid" => CollectionMethod.Prepaid,
        _ => null,
    };

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? "",
        PlanName = s.Product?.Name ?? "",
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value ?? "",
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false,
    };

    private async Task<IDisposable> LockAsync(string reference, CancellationToken ct)
    {
        var gate = Locks[(uint)reference.GetHashCode() % (uint)Locks.Length];
        try
        {
            await gate.WaitAsync(TimeSpan.FromSeconds(_settings.CallBudgetSeconds), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SubscriptionFailure(503, "Another request is in progress. Please retry.");
        }
        return new Releaser(gate);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _gate;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) => RunAsync(call, ct, write: false);

    private Task<T> WriteAsync<T>(Func<CancellationToken, Task<T>> call) => RunAsync(call, CancellationToken.None, write: true);

    /// <summary>One boundary: call budget + translation of every SDK failure to a caller-safe one.</summary>
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool write)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the caller hung up
        }
        catch (OperationCanceledException ex)
        {
            throw Unreachable(ex, write, "budget exceeded");
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw Unreachable(ex, write, "unreadable success body");
            throw FromStatus(ex, (int)ex.StatusCode, null);
        }
        catch (ApiException ex)
        {
            throw FromStatus(ex, (int)ex.StatusCode, Message422(ex));
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            throw Unreachable(ex, write, ex.GetType().Name);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new SubscriptionFailure(502, "Billing provider is unavailable.", null, ex);
        }
    }

    private Exception Unreachable(Exception ex, bool write, string why)
    {
        _logger.LogWarning(ex, "Maxio call gave no usable answer ({Why}); write={Write}", why, write);
        return write
            ? new AmbiguousWriteException(ex)
            : new SubscriptionFailure(503, "Billing provider did not answer. Please retry.", null, ex);
    }

    private SubscriptionFailure FromStatus(ApiException ex, int status, string? providerMessage)
    {
        _logger.LogWarning("Maxio answered {Status} for {Method} {Path}: {Detail}",
            status, ex.Method, ex.RequestUri?.AbsolutePath, providerMessage ?? RawBody(ex));

        if (status == 422)
            return new SubscriptionFailure(422, providerMessage ?? "Billing rejected the request.", status, ex);
        if (status == 404)
            return new SubscriptionFailure(502, "Billing resource not found (check Maxio configuration).", status, ex);
        if (status == 429 || status >= 500)
            return new SubscriptionFailure(503, "Billing provider is temporarily unavailable.", status, ex);
        return new SubscriptionFailure(502, "Billing provider rejected the request.", status, ex);
    }

    private static string? RawBody(ApiException ex)
    {
        var raw = ex switch
        {
            ApiException<RawError> r => r.Error.ReadAsString(),
            _ => null,
        };
        return raw is { Length: > 300 } ? raw[..300] : raw;
    }

    private static string? Message422(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var l):
                return string.Join("; ", l.Errors);
            case ApiException<CancelSubscriptionError> e:
                if (e.Error.TryGetCancelSubscriptionErrorResponse(out var c))
                {
                    if (c.TryGetErrorListResponseModel(out var cl)) return string.Join("; ", cl.Errors);
                    if (c.TryGetSingleErrorResponseModel(out var cs)) return cs.Error;
                }
                return null;
            default:
                return null;
        }
    }
}
