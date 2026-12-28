using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PagedResult<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<PagedResult<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one place that talks to Maxio. Every SDK call goes through <see cref="Sdk{T}"/> (global concurrency cap),
/// every public operation runs under one deadline and one error ladder (<see cref="Guard{T}"/>).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    // Maxio allows 4 concurrent calls per site.
    private static readonly SemaphoreSlim SiteGate = new(4, 4);
    private static readonly string[] EndOfLife = { "canceled", "expired", "failed_to_create", "trial_ended" };
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------

    public Task<PagedResult<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Guard("list-plans", readOnly: true, ct, async t =>
        {
            var plans = await WalkPlans(t);
            return new PagedResult<PlanDto>(plans.Items.Select(ToPlan).ToList(), plans.IsComplete, plans.NextPage);
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guard("subscribe", readOnly: false, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionFailure(400, "A plan handle is required.");
            await RequirePlan(planHandle, t);

            var customerRef = CustomerReference(userName);
            var customer = await EnsureCustomer(userName, customerRef, t);
            var customerId = customer.Id ?? throw Provider("Maxio returned a customer without an id.");

            var subRef = $"eshop-sub-{Hash($"{customerRef}|{planHandle}")}";
            var sub = await _converge.Once("sub:" + subRef,
                async c => (await WalkSubscriptions(customerId, c)).Items
                    .FirstOrDefault(s => HasPlan(s, planHandle) && IsLive(s)),
                async c =>
                {
                    var created = await Sdk(() => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerReference = customerRef,
                                    Reference = subRef,
                                    // Plans need no card on file: bill by invoice instead of charging a stored card.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, cancellationToken: c), c);
                    return created.Subscription ?? throw Provider("Maxio returned no subscription.");
                }, t);
            _logger.LogInformation("Subscribe: subscription {SubscriptionId} plan {Plan} state {State}", sub.Id, planHandle, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<PagedResult<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Guard("list-subscriptions", readOnly: true, ct, async t =>
        {
            var customer = await FindCustomer(CustomerReference(userName), t);
            if (customer?.Id is not int id) return new PagedResult<SubscriptionDto>(Array.Empty<SubscriptionDto>(), true, null);
            var walk = await WalkSubscriptions(id, t);
            var mine = walk.Items.Where(InFamily).Select(ToDto).ToList();
            return new PagedResult<SubscriptionDto>(mine, walk.IsComplete, walk.NextPage);
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Guard("switch", readOnly: false, ct, async t =>
        {
            if (string.IsNullOrWhiteSpace(newPlanHandle))
                throw new SubscriptionFailure(400, "A plan handle is required.");
            var current = await Owned(userName, subscriptionId, t);
            await RequirePlan(newPlanHandle, t);
            if (HasPlan(current, newPlanHandle) && IsLive(current)) return ToDto(current);
            if (!IsLive(current)) throw new SubscriptionFailure(409, "The subscription is not active and cannot be switched.");

            var moved = await _converge.Once($"switch:{subscriptionId}:{newPlanHandle}",
                async c =>
                {
                    var s = (await ReadSub(subscriptionId, c)) ?? throw NotFound();
                    return HasPlan(s, newPlanHandle) && IsLive(s) ? s : null;
                },
                async c =>
                {
                    var r = await Sdk(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = newPlanHandle },
                            },
                        }, NoRetry, c), c);
                    return r.Subscription ?? throw Provider("Maxio returned no subscription.");
                }, t);
            _logger.LogInformation("Switch: subscription {SubscriptionId} now on {Plan}", subscriptionId, newPlanHandle);
            return ToDto(moved);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guard("cancel", readOnly: false, ct, async t =>
        {
            await Owned(userName, subscriptionId, t);
            var canceled = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = (await ReadSub(subscriptionId, c)) ?? throw NotFound();
                    return s.State is { } st && st.Is("canceled") ? s : null;
                },
                async c =>
                {
                    var r = await Sdk(() => _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c), c);
                    return r.Subscription ?? throw Provider("Maxio returned no subscription.");
                }, t);
            _logger.LogInformation("Cancel: subscription {SubscriptionId} state {State}", subscriptionId, canceled.State?.Value);
            return ToDto(canceled);
        });

    // ---- plans ---------------------------------------------------------------------------------------

    private async Task<PagedResult<Product>> WalkPlans(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Sdk(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct), ct);
            items.AddRange(batch.Select(b => b.Product).Where(p => p is { Handle: not null }).Select(p => p!));
            if (batch.Count < PerPage) return new PagedResult<Product>(items, true, null);
        }
        return new PagedResult<Product>(items, false, MaxPages + 1);
    }

    private async Task RequirePlan(string handle, CancellationToken ct)
    {
        var plans = await WalkPlans(ct);
        if (plans.Items.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return;
        if (!plans.IsComplete) throw new SubscriptionFailure(503, "The plan list could not be read in full; try again.", retryAfterSeconds: 5);
        throw new SubscriptionFailure(422, $"Unknown plan '{handle}'.");
    }

    // ---- customers -----------------------------------------------------------------------------------

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Sdk(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null; // a genuine miss; an unreadable body is NOT a miss and escapes as ResponseDeserializationException
        }
    }

    private Task<Customer> EnsureCustomer(string userName, string reference, CancellationToken ct) =>
        _converge.Once("cust:" + reference,
            c => FindCustomer(reference, c),
            async c =>
            {
                var email = userName.Contains('@') ? userName : $"{reference}@users.invalid";
                var local = email[..email.IndexOf('@')];
                var created = await Sdk(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: c), c);
                return created.Customer;
            }, ct);

    // ---- subscriptions ---------------------------------------------------------------------------------

    private async Task<PagedResult<Subscription>> WalkSubscriptions(int customerId, CancellationToken ct)
    {
        var items = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Sdk(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage },
                cancellationToken: ct), ct);
            items.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null).Select(s => s!));
            if (batch.Count < PerPage) return new PagedResult<Subscription>(items, true, null);
        }
        return new PagedResult<Subscription>(items, false, MaxPages + 1);
    }

    private async Task<Subscription?> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            var r = await Sdk(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    /// <summary>The subscription, only if it belongs to the caller's customer; anything else is a 404 (no probing).</summary>
    private async Task<Subscription> Owned(string userName, int id, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        var sub = await ReadSub(id, ct);
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal) || !InFamily(sub))
            throw NotFound();
        return sub;
    }

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private static bool HasPlan(Subscription s, string handle) =>
        string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s) => s.State is { } st && !EndOfLife.Any(st.Is);

    // ---- mapping ---------------------------------------------------------------------------------------

    private static PlanDto ToPlan(Product p) => new(p.Handle!, p.Name ?? p.Handle!, p.PriceInCents ?? 0,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle ?? "", s.Product?.Name ?? "", s.Product?.PriceInCents ?? 0,
        (s.Product?.PriceInCents ?? 0) / 100m, s.State?.Value ?? "unknown",
        s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);

    // ---- identity ----------------------------------------------------------------------------------------

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32].ToLowerInvariant();

    /// <summary>The customer's reference at Maxio: derived from the token's identity, never supplied by the caller.</summary>
    internal static string CustomerReference(string userName) =>
        "eshop-user-" + Hash(userName.Trim().ToLowerInvariant());

    // ---- plumbing ----------------------------------------------------------------------------------------

    private static SubscriptionFailure NotFound() => new(404, "Subscription not found.");
    private static SubscriptionFailure Provider(string m) => new(502, m);

    private static async Task<T> Sdk<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await SiteGate.WaitAsync(ct);
        try { return await call(); }
        finally { SiteGate.Release(); }
    }

    /// <summary>One deadline for the whole operation; reads also stop when the caller hangs up, writes never do.</summary>
    private async Task<T> Guard<T>(string op, bool readOnly, CancellationToken caller, Func<CancellationToken, Task<T>> body)
    {
        using var cts = readOnly ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionFailure) { throw; }
        catch (OperationCanceledException) when (caller.IsCancellationRequested && readOnly) { throw; }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "{Operation}: deadline exceeded", op);
            throw new SubscriptionFailure(503, "The billing provider did not answer in time; please retry.", ex, 5);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "{Operation}: Maxio answered {Status}: {Detail}", op, status, Detail(ex));
            throw status switch
            {
                401 or 403 => new SubscriptionFailure(502, "Billing provider unavailable.", ex),
                429 => new SubscriptionFailure(503, "Billing provider is busy; please retry.", ex, 5),
                404 => new SubscriptionFailure(404, "Not found.", ex),
                >= 400 and < 500 => new SubscriptionFailure(status == 409 ? 409 : 422,
                    "The billing provider rejected the request: " + Detail(ex), ex),
                _ => new SubscriptionFailure(503, "Billing provider unavailable; please retry.", ex, 5),
            };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio unreachable or silent", op);
            throw new SubscriptionFailure(503, "Billing provider unavailable; please retry.", ex, 5);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials missing or unusable", op);
            throw new SubscriptionFailure(502, "Billing provider unavailable.", ex);
        }
    }

    /// <summary>Caller-safe, truncated error detail: the provider's error list or raw text, never SDK type names.</summary>
    private static string Detail(ApiException ex)
    {
        string? text = null;
        switch (ex)
        {
            case ApiException<RawError> raw: text = SafeRead(raw.Error); break;
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e:
                text = e.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null; break;
            case ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e:
                text = e.Error.TryGetErrorListResponseModel(out var l2) ? string.Join("; ", l2.Errors) : null; break;
            case ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> e:
                text = e.Error.TryGetRawError(out var r) ? SafeRead(r) : "customer rejected"; break;
            case ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> e:
                text = e.Error.TryGetRawError(out var r2) ? SafeRead(r2) : "cancel rejected"; break;
        }
        text ??= $"HTTP {(int)ex.StatusCode}";
        return text.Length > 300 ? text[..300] : text;
    }

    private static string? SafeRead(RawError r)
    {
        try { return r.ReadAsString(); } catch { return null; }
    }
}
