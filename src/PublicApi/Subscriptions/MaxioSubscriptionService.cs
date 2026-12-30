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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record.
/// The Maxio customer "reference" is the caller's (lower-cased) user name, so no local store is needed.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // Every write (each non-GET call) goes out once: the SDK must never resend it.
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionTurns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        UserManager<ApplicationUser> users, SubscriptionTurns turns, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _users = users;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public API

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(write: false, ct, async token =>
        {
            var (all, truncated) = await ReadFamilyProducts(token);
            var plans = OfferedOf(all).Select(ToPlan).ToList();
            return new PlanList { Plans = plans, Truncated = truncated };
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string callerName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(write: false, ct, async token =>
        {
            var callerRef = CallerRef(callerName);
            var customerId = await FindCustomerId(callerRef, token);
            if (customerId is null) return Array.Empty<SubscriptionDto>();

            var (all, _) = await ReadFamilyProducts(token);
            var familyIds = all.Where(p => p.Id.HasValue).Select(p => p.Id!.Value).ToHashSet();
            var subs = await ListCustomerSubscriptions(customerId.Value, token);
            return subs.Where(s => s.Product?.Id is int pid && familyIds.Contains(pid))
                       .Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(string callerName, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailureKind.BadRequest, "planHandle is required.");
        var handle = planHandle.Trim();
        var callerRef = CallerRef(callerName);

        return Bounded(write: true, ct, token => _turns.Take(callerRef, async () =>
        {
            // The handle must be one this application offers - checked before any write.
            var (all, truncated) = await ReadFamilyProducts(token);
            if (truncated)
                throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The plan catalog could not be read completely; try again later.");
            var plan = OfferedOf(all).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
                ?? throw new SubscriptionException(SubscriptionFailureKind.BadRequest, $"Plan '{handle}' is not available.");

            var customerId = await EnsureCustomer(callerName, callerRef, token);

            // A second request for a plan the caller already holds live is a repeat: the existing record is the answer.
            var existing = FindLive(await ListCustomerSubscriptions(customerId, token), plan);
            if (existing is not null) return ToDto(existing);

            try
            {
                var created = await Call("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = CollectionMethodOf(_options.PaymentCollectionMethod),
                            },
                        },
                    }, WriteOnce, token));
                var sub = created.Subscription
                    ?? throw new SubscriptionException(SubscriptionFailureKind.UnknownOutcome, "Maxio returned no subscription; the outcome is unknown.");
                _logger.LogInformation("Subscribed: subscription {SubscriptionId} plan {Plan}", sub.Id, plan.Handle);
                return ToDto(sub);
            }
            catch (MaxioCallException e) when (e.Transport || e.Status == 422)
            {
                var again = FindLive(await ListCustomerSubscriptions(customerId, token), plan);
                if (again is not null) return ToDto(again);
                throw;
            }
        }, token));
    }

    public Task<SubscriptionDto> SwitchAsync(string callerName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailureKind.BadRequest, "planHandle is required.");
        var handle = planHandle.Trim();
        var callerRef = CallerRef(callerName);

        return Bounded(write: true, ct, token => _turns.Take(callerRef, async () =>
        {
            var (all, truncated) = await ReadFamilyProducts(token);
            if (truncated)
                throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "The plan catalog could not be read completely; try again later.");
            var plan = OfferedOf(all).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
                ?? throw new SubscriptionException(SubscriptionFailureKind.BadRequest, $"Plan '{handle}' is not available.");

            var owned = await RequireOwned(callerRef, subscriptionId, all, token);
            if (IsLive(owned) && OnPlan(owned, plan)) return ToDto(owned); // already there: repeat

            if (!IsLive(owned))
                throw new SubscriptionException(SubscriptionFailureKind.Rejected, "The subscription is not active and cannot be switched.");

            try
            {
                var migrated = await Call("MigrateSubscriptionProduct", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, WriteOnce, token));
                var sub = migrated.Subscription
                    ?? throw new SubscriptionException(SubscriptionFailureKind.UnknownOutcome, "Maxio returned no subscription; the outcome is unknown.");
                _logger.LogInformation("Switched: subscription {SubscriptionId} to plan {Plan}", subscriptionId, plan.Handle);
                return ToDto(sub);
            }
            catch (MaxioCallException e) when (e.Transport || e.Status == 422)
            {
                var again = (await Call("ReadSubscription", () => ReadSub(subscriptionId, token))).Subscription;
                if (again is not null && IsLive(again) && OnPlan(again, plan)) return ToDto(again);
                throw;
            }
        }, token));
    }

    public Task<SubscriptionDto> CancelAsync(string callerName, int subscriptionId, CancellationToken ct)
    {
        var callerRef = CallerRef(callerName);

        return Bounded(write: true, ct, token => _turns.Take(callerRef, async () =>
        {
            var (all, _) = await ReadFamilyProducts(token);
            var owned = await RequireOwned(callerRef, subscriptionId, all, token);
            if (IsCanceled(owned)) return ToDto(owned); // already in that state: repeat

            try
            {
                var canceled = await Call("CancelSubscription", () => _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, WriteOnce, token));
                var sub = canceled.Subscription
                    ?? (await Call("ReadSubscription", () => ReadSub(subscriptionId, token))).Subscription
                    ?? throw new SubscriptionException(SubscriptionFailureKind.UnknownOutcome, "Maxio returned no subscription; the outcome is unknown.");
                _logger.LogInformation("Canceled: subscription {SubscriptionId}", subscriptionId);
                return ToDto(sub);
            }
            catch (MaxioCallException e) when (e.Transport || e.Status == 422)
            {
                var again = (await Call("ReadSubscription", () => ReadSub(subscriptionId, token))).Subscription;
                if (again is not null && IsCanceled(again)) return ToDto(again);
                throw;
            }
        }, token));
    }

    // ---------------------------------------------------------------- Maxio reads/writes

    private async Task<(List<Product> All, bool Truncated)> ReadFamilyProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await Call("ListProductsForProductFamily", () => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PlanPageSize,
                    IncludeArchived = true,
                }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null)!);
            if (batch.Count < PlanPageSize) return (all, false);
        }
        return (all, true); // cap hit with a full last page
    }

    private static IEnumerable<Product> OfferedOf(IEnumerable<Product> all) =>
        all.Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle) && p.Id.HasValue);

    private async Task<int?> FindCustomerId(string callerRef, CancellationToken ct)
    {
        try
        {
            var response = await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = callerRef },
                cancellationToken: ct));
            var customer = response.Customer;
            return customer?.Id;
        }
        catch (MaxioCallException e) when (e.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string callerName, string callerRef, CancellationToken ct)
    {
        var id = await FindCustomerId(callerRef, ct);
        if (id is not null) return id.Value;

        var user = await _users.FindByNameAsync(callerName);
        var email = user?.Email ?? (callerRef.Contains('@') ? callerRef : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(SubscriptionFailureKind.Rejected, "The account has no e-mail address; it cannot be subscribed.");
        var at = email.IndexOf('@');
        var first = at > 0 ? email[..at] : email;

        try
        {
            var created = await Call("CreateCustomer", () => _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "Customer",
                            Email = email,
                            Reference = callerRef,
                        },
                    },
                }, WriteOnce, ct));
            return created.Customer?.Id
                ?? throw new SubscriptionException(SubscriptionFailureKind.UnknownOutcome, "Maxio returned no customer; the outcome is unknown.");
        }
        catch (MaxioCallException e) when (e.Transport || e.Status == 422)
        {
            var again = await FindCustomerId(callerRef, ct);
            if (again is not null) return again.Value;
            throw;
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await Call("ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct));
        return list.Select(r => r.Subscription).Where(s => s is not null).ToList()!;
    }

    private Task<SubscriptionResponse> ReadSub(int subscriptionId, CancellationToken ct) =>
        _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);

    /// <summary>Ownership gate: the id must be among the caller's own subscriptions, in this family.</summary>
    private async Task<Subscription> RequireOwned(string callerRef, int subscriptionId, List<Product> familyProducts, CancellationToken ct)
    {
        var notFound = new SubscriptionException(SubscriptionFailureKind.NotFound, "Subscription not found.");
        var customerId = await FindCustomerId(callerRef, ct) ?? throw notFound;
        var familyIds = familyProducts.Where(p => p.Id.HasValue).Select(p => p.Id!.Value).ToHashSet();
        var sub = (await ListCustomerSubscriptions(customerId, ct))
            .FirstOrDefault(s => s.Id == subscriptionId && s.Product?.Id is int pid && familyIds.Contains(pid));
        return sub ?? throw notFound;
    }

    // ---------------------------------------------------------------- helpers

    private static MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethodOf(string? configured) =>
        (configured?.Trim().ToLowerInvariant()) switch
        {
            "automatic" => CollectionMethod.Automatic,
            "invoice" => CollectionMethod.Invoice,
            "prepaid" => CollectionMethod.Prepaid,
            _ => CollectionMethod.Remittance,
        };

    private static string CallerRef(string callerName) => callerName.Trim().ToLowerInvariant();

    private static bool IsCanceled(Subscription s) => s.State is { } st && st == SubscriptionState.Canceled;

    private static bool IsLive(Subscription s) =>
        s.State is { } st && !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    private static bool OnPlan(Subscription s, Product plan) =>
        s.Product is { } p && (p.Id == plan.Id || string.Equals(p.Handle, plan.Handle, StringComparison.Ordinal));

    private static Subscription? FindLive(IEnumerable<Subscription> subs, Product plan) =>
        subs.FirstOrDefault(s => IsLive(s) && OnPlan(s, plan));

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            PlanHandle = s.Product?.Handle ?? "",
            PlanName = s.Product?.Name ?? "",
            PriceInCents = cents,
            Price = cents / 100m,
            State = s.State?.Value ?? "",
            NextBillingDate = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt,
        };
    }

    // ---------------------------------------------------------------- error boundary

    private sealed class MaxioCallException : Exception
    {
        public int? Status { get; }
        public bool Transport { get; }
        public MaxioCallException(int? status, bool transport, string message, Exception inner)
            : base(message, inner) { Status = status; Transport = transport; }
    }

    /// <summary>One ladder for every SDK call; nothing from the SDK reaches the caller.</summary>
    private async Task<T> Call<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) // typed (Case A), RawError (Case B) and ResponseDeserializationException alike
        {
            var status = (int)ex.StatusCode;
            var detail = Describe(ex);
            _logger.LogWarning("Maxio {Operation} answered {Status}. {Detail} ({SdkMessage})", operation, status, detail, ex.Message);
            // an unreadable 2xx body: the call may have succeeded - treat as unknown
            throw new MaxioCallException(status, transport: status is >= 200 and < 300, $"Maxio {operation} failed", ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation} got no usable response", operation);
            throw new MaxioCallException(null, transport: true, $"Maxio {operation} unreachable", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied ({Operation})", operation);
            throw new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is temporarily unavailable.", ex);
        }
    }

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> raw => Truncate(raw.Error.ReadAsString()),
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => Truncate(string.Join("; ", m.Errors)),
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => Truncate(string.Join("; ", m.Errors)),
        _ => null,
    };

    private static string? Truncate(string? s) => s is { Length: > 500 } ? s[..500] : s;

    private async Task<T> Bounded<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        // Reads are tied to the caller's abort token; a write runs on the budget alone so a hang-up
        // never cuts it after Maxio may have acted.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (MaxioCallException e)
        {
            throw Translate(e, write);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !(ct.IsCancellationRequested && !write))
        {
            throw new SubscriptionException(
                write ? SubscriptionFailureKind.UnknownOutcome : SubscriptionFailureKind.Unavailable,
                write ? "The request timed out; its outcome is unknown." : "Billing did not answer in time.");
        }
    }

    private SubscriptionException Translate(MaxioCallException e, bool write)
    {
        if (e.Transport)
            return new SubscriptionException(
                write ? SubscriptionFailureKind.UnknownOutcome : SubscriptionFailureKind.Unavailable,
                write ? "Billing did not confirm the request; its outcome is unknown." : "Billing is temporarily unavailable.", e);
        return e.Status switch
        {
            404 => new SubscriptionException(SubscriptionFailureKind.NotFound, "Not found.", e),
            401 or 403 or 429 or null => new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is temporarily unavailable.", e),
            >= 500 => new SubscriptionException(SubscriptionFailureKind.Unavailable, "Billing is temporarily unavailable.", e),
            _ => new SubscriptionException(SubscriptionFailureKind.Rejected, "Billing rejected the request.", e),
        };
    }
}
