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
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService : ISubscriptionService
{
    // Every write passes this: the SDK never resends a write; a repeat is settled by a read instead.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int PlanPageSize = 200;
    private const int PlanMaxPages = 10;
    private const string REFERENCE_PREFIX = "eshop-user:";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly KeyedTurns _turns;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, KeyedTurns turns, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _turns = turns;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<SubscriptionPlanListing> ListPlansAsync(CancellationToken ct) =>
        Guarded(ct, readOnly: true, t => LoadPlansAsync(t));

    private async Task<SubscriptionPlanListing> LoadPlansAsync(CancellationToken ct)
    {
        var listing = new SubscriptionPlanListing();
        for (var page = 1; page <= PlanMaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null) continue;
                listing.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (items.Count < PlanPageSize) return listing;
        }

        listing.IsComplete = false;
        return listing;
    }

    /// <summary>The handle must be one the plan listing offers (cross-operation invariant).</summary>
    private async Task EnsurePlanOffered(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(422, "A plan handle is required.");

        var listing = await LoadPlansAsync(ct);
        if (listing.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;

        if (!listing.IsComplete)
            throw new SubscriptionException(502, "The plan catalog could not be read completely; try again later.");
        throw new SubscriptionException(422, $"'{planHandle}' is not an available subscription plan.");
    }

    // ---------------------------------------------------------------- subscribe

    public Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Guarded(ct, readOnly: false, async t =>
        {
            await EnsurePlanOffered(planHandle, t);
            var reference = ReferenceFor(userName);

            // Two copies of the same caller's subscribe take turns; the second finds the first's record.
            return await _turns.TakeAsync(reference, async () =>
            {
                var customerId = await EnsureCustomerAsync(userName, reference, t);
                var created = false;
                var sub = await RunRepeatWrite("CreateSubscription",
                    applied: c => FindLiveOnPlanAsync(customerId, planHandle, c),
                    write: async c =>
                    {
                        created = true;
                        var resp = await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = planHandle,
                                        CustomerId = customerId,
                                        // The storefront captures no card: bill by invoice (remittance).
                                        PaymentCollectionMethod = CollectionMethod.Remittance
                                    }
                                }
                            }, SendOnce, c);
                        return resp.Subscription;
                    }, t, onApplied: () => created = false);
                _logger.LogInformation("Subscription {SubscriptionId} for {Reference} on {Plan}: state {State} (created={Created})",
                    sub.Id, reference, planHandle, sub.State?.Value, created);
                return (ToDto(sub), created);
            }, t);
        });

    // ---------------------------------------------------------------- list

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Guarded<IReadOnlyList<SubscriptionDto>>(ct, readOnly: true, async t =>
        {
            var customerId = await FindCustomerIdAsync(ReferenceFor(userName), t);
            if (customerId is null) return Array.Empty<SubscriptionDto>(); // never creates a customer
            var subs = await ListCustomerSubscriptionsAsync(customerId.Value, t);
            return subs.Select(ToDto).ToList();
        });

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guarded(ct, readOnly: false, async t =>
        {
            await EnsurePlanOffered(planHandle, t);
            var customerId = await RequireOwnedAsync(userName, subscriptionId, t);

            return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var current = await ReadOwnedAsync(customerId, subscriptionId, t);
                if (!IsLive(current))
                    throw new SubscriptionException(409, "Only an active subscription can switch plans.");

                var sub = await RunRepeatWrite("MigrateSubscriptionProduct",
                    applied: async c =>
                    {
                        var s = await ReadOwnedAsync(customerId, subscriptionId, c);
                        return IsLive(s) && s.Product?.Handle == planHandle ? s : null;
                    },
                    write: async c =>
                    {
                        var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                                }
                            }, SendOnce, c);
                        return resp.Subscription;
                    }, t);
                _logger.LogInformation("Subscription {SubscriptionId} now on plan {Plan} (state {State})",
                    subscriptionId, planHandle, sub.State?.Value);
                return ToDto(sub);
            }, t);
        });

    // ---------------------------------------------------------------- cancel

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Guarded(ct, readOnly: false, async t =>
        {
            var customerId = await RequireOwnedAsync(userName, subscriptionId, t);

            return await _turns.TakeAsync("sub:" + subscriptionId, async () =>
            {
                var sub = await RunRepeatWrite("CancelSubscription",
                    applied: async c =>
                    {
                        var s = await ReadOwnedAsync(customerId, subscriptionId, c);
                        return s.State == SubscriptionState.Canceled ? s : null;
                    },
                    write: async c =>
                    {
                        var resp = await _client.SubscriptionStatus.CancelSubscription(
                            new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, c);
                        return resp.Subscription;
                    }, t);
                _logger.LogInformation("Subscription {SubscriptionId} cancelled (state {State})", subscriptionId, sub.State?.Value);
                return ToDto(sub);
            }, t);
        });

    // ---------------------------------------------------------------- customers / ownership

    private static string ReferenceFor(string userName) => REFERENCE_PREFIX + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = resp.Customer;
            // The reference is the ownership link: it must match exactly what we derived.
            return c.Id is not null && string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c.Id : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(reference, ct);
        if (existing is not null) return existing.Value;

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(422, "The account needs an email address before it can subscribe.");

        var customer = await RunRepeatWrite("CreateCustomer",
            applied: async c =>
            {
                var id = await FindCustomerIdAsync(reference, c);
                return id is null ? null : new Customer { Id = id };
            },
            write: async c =>
            {
                var resp = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user.UserName ?? userName,
                                LastName = "Shopper",
                                Email = user.Email,
                                Reference = reference
                            }
                        }
                    }, SendOnce, c);
                return resp.Customer;
            }, ct);

        return customer.Id ?? throw new SubscriptionException(502, "The billing provider returned no customer id.");
    }

    /// <summary>Resolves the caller's customer and requires the subscription to be one of theirs (404 otherwise).</summary>
    private async Task<int> RequireOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(ReferenceFor(userName), ct);
        if (customerId is null) throw NotFound();
        var subs = await ListCustomerSubscriptionsAsync(customerId.Value, ct);
        if (!subs.Any(s => s.Id == subscriptionId)) throw NotFound();
        return customerId.Value;
    }

    private async Task<MaxioSubscription> ReadOwnedAsync(int customerId, int subscriptionId, CancellationToken ct)
    {
        MaxioSubscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw NotFound();
        }
        if (sub is null || (sub.Customer?.Id is int cid && cid != customerId)) throw NotFound();
        return sub;
    }

    private async Task<List<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null && s.Id is not null).Select(s => s!).ToList();
    }

    private async Task<MaxioSubscription?> FindLiveOnPlanAsync(int customerId, string planHandle, CancellationToken ct) =>
        (await ListCustomerSubscriptionsAsync(customerId, ct))
        .FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);

    private static SubscriptionException NotFound() => new(404, "Subscription not found.");

    private static bool IsLive(MaxioSubscription s) =>
        s.State is not null
        && s.State != SubscriptionState.Canceled
        && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate
        && s.State != SubscriptionState.TrialEnded;

    private static SubscriptionDto ToDto(MaxioSubscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt
    };

    // ---------------------------------------------------------------- repeat-write machinery

    /// <summary>
    /// read first (a match is the success) -> write sent once -> after a dropped call, or a refusal saying it
    /// exists / is in that state, the read once more. Any other refusal stands.
    /// </summary>
    private async Task<T> RunRepeatWrite<T>(string op, Func<CancellationToken, Task<T?>> applied,
        Func<CancellationToken, Task<T?>> write, CancellationToken ct, Action? onApplied = null) where T : class
    {
        var existing = await applied(ct);
        if (existing is not null) { onApplied?.Invoke(); return existing; }

        try
        {
            var written = await write(ct);
            if (written is not null) return written;
            // 2xx without the record: the outcome is unknown until the read says otherwise.
            return await Settle(op, applied, ct, onApplied, null);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            return await Settle(op, applied, ct, onApplied, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await Settle(op, applied, ct, onApplied, ex);
        }
        catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            var again = await applied(ct);
            if (again is not null) { onApplied?.Invoke(); return again; }
            throw Translate(ex);
        }
    }

    private async Task<T> Settle<T>(string op, Func<CancellationToken, Task<T?>> applied, CancellationToken ct,
        Action? onApplied, Exception? cause) where T : class
    {
        _logger.LogWarning(cause, "{Operation}: outcome unknown, reading back", op);
        var found = await applied(ct);
        if (found is not null) return found;
        throw new SubscriptionException(cause is SdkTimeoutException ? 504 : 502,
            "The billing provider did not confirm the change; its outcome is unknown. Check your subscriptions before retrying.", cause);
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>One whole-request budget; every provider failure becomes a SubscriptionException at this boundary.</summary>
    private async Task<T> Guarded<T>(CancellationToken requestAborted, bool readOnly, Func<CancellationToken, Task<T>> body)
    {
        // A write must not be cut short by a client hang-up after the provider may have acted: budget only.
        using var cts = readOnly ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted) : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested || !readOnly)
        {
            throw new SubscriptionException(504, "The billing provider did not answer in time.");
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning(ex, "Maxio refused {Method} {Status}: {Detail}", api.Method, status, detail);
                return status switch
                {
                    400 or 409 or 422 => new SubscriptionException(422, detail ?? "The billing provider refused the request.", ex),
                    429 => new SubscriptionException(503, "The billing provider is busy; try again shortly.", ex),
                    // 401/403 are our credentials, 404 is unexpected for ids we resolved, 5xx is theirs.
                    _ => new SubscriptionException(502, "The billing provider is unavailable.", ex)
                };
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string? Detail(ApiException api)
    {
        switch (api)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out _):
                return "The subscription cannot be cancelled in its current state.";
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _):
                return "The billing provider rejected the customer details.";
            default:
                return null;
        }
    }
}
