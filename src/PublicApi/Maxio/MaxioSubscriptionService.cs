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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken ct);
    Task<SubscriptionResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken ct);
    Task<SubscriptionResult> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionResult> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Subscribe / switch / cancel against Maxio Advanced Billing. All operations of one user take turns
/// (keyed by the user's reference); repeats are answered by reading what Maxio already holds.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private const int MaxCustomerSubscriptions = 500;

    /// <summary>Shared retries-off options passed to every write so the SDK never resends one.</summary>
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Turns turns, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    // ---------- reads ----------

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(() => ReadPlansAsync(cts.Token));
    }

    public async Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(async () =>
        {
            var customer = await FindCustomerAsync(subscriber.Reference, cts.Token);
            var result = new SubscriptionList();
            if (customer?.Id is int customerId)
            {
                var subs = await ListOwnedAsync(customerId, cts.Token);
                result.Subscriptions = subs.Select(ToDto).ToList();
            }
            return result;
        });
    }

    // ---------- subscribe ----------

    public async Task<SubscriptionResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");

        using var cts = Budget(ct, linkRequest: false); // a write is never cut short by the caller hanging up
        var token = cts.Token;
        return await Guard(() => _turns.Take(subscriber.Reference, async () =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            if (plan.RequireCreditCard == true)
                throw new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                    "This plan requires a payment method, which this API does not capture.");

            var customerId = await EnsureCustomerAsync(subscriber, token);

            // Repeat: the caller already holds a live subscription to this plan.
            var existing = await FindLiveOnPlanAsync(customerId, plan.Handle!, token);
            if (existing != null)
            {
                _logger.LogInformation("Subscribe repeat: user {Reference} already on {Plan} (subscription {Id})",
                    subscriber.Reference, plan.Handle, existing.Id);
                return new SubscriptionResult { Subscription = ToDto(existing), Created = false };
            }

            var created = await WriteAsync("CreateSubscription",
                async () =>
                {
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = ParseCollectionMethod(_settings.PaymentCollectionMethod),
                            },
                        },
                    }, WriteOptions, token);
                    return response.Subscription;
                },
                async () => await FindLiveOnPlanAsync(customerId, plan.Handle!, token),
                token);

            _logger.LogInformation("Subscribed user {Reference} to {Plan} (subscription {Id})",
                subscriber.Reference, plan.Handle, created.Id);
            return new SubscriptionResult { Subscription = ToDto(created), Created = true };
        }, token));
    }

    // ---------- switch ----------

    public async Task<SubscriptionResult> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "A plan handle is required.");

        using var cts = Budget(ct, linkRequest: false);
        var token = cts.Token;
        return await Guard(() => _turns.Take(subscriber.Reference, async () =>
        {
            var plan = await RequirePlanAsync(planHandle, token);
            var current = await RequireOwnedAsync(subscriber, subscriptionId, token);

            if (IsLive(current) && HasHandle(current, plan.Handle!))
                return new SubscriptionResult { Subscription = ToDto(current), Created = false };
            if (!IsLive(current))
                throw new SubscriptionException(HttpStatusCode.Conflict, "The subscription is not active and cannot be switched.");

            var switched = await WriteAsync("MigrateSubscriptionProduct",
                async () =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, WriteOptions, token);
                    return response.Subscription;
                },
                async () =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, token);
                    return s != null && IsLive(s) && HasHandle(s, plan.Handle!) ? s : null;
                },
                token);

            _logger.LogInformation("Switched subscription {Id} of user {Reference} to {Plan}",
                subscriptionId, subscriber.Reference, plan.Handle);
            return new SubscriptionResult { Subscription = ToDto(switched), Created = false };
        }, token));
    }

    // ---------- cancel ----------

    public async Task<SubscriptionResult> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        using var cts = Budget(ct, linkRequest: false);
        var token = cts.Token;
        return await Guard(() => _turns.Take(subscriber.Reference, async () =>
        {
            var current = await RequireOwnedAsync(subscriber, subscriptionId, token);
            if (current.State == SubscriptionState.Canceled)
                return new SubscriptionResult { Subscription = ToDto(current), Created = false };

            var canceled = await WriteAsync("CancelSubscription",
                async () =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, WriteOptions, token);
                    return response.Subscription;
                },
                async () =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, token);
                    return s != null && s.State == SubscriptionState.Canceled ? s : null;
                },
                token);

            _logger.LogInformation("Canceled subscription {Id} of user {Reference}", subscriptionId, subscriber.Reference);
            return new SubscriptionResult { Subscription = ToDto(canceled), Created = false };
        }, token));
    }

    // ---------- Maxio helpers ----------

    public static CollectionMethod? ParseCollectionMethod(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "automatic" => CollectionMethod.Automatic,
        "remittance" => CollectionMethod.Remittance,
        "prepaid" => CollectionMethod.Prepaid,
        "invoice" => CollectionMethod.Invoice,
        _ => null,
    };

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var list = new PlanList();
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = page, PerPage = PageSize },
                cancellationToken: ct);
            foreach (var item in products)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt != null) continue;
                list.Plans.Add(ToPlan(p));
            }
            if (products.Count < PageSize) return Finish(list, true);
        }
        return Finish(list, false);

        static PlanList Finish(PlanList l, bool complete) { l.IsComplete = complete; return l; }
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    /// <summary>Resolves a handle against the plans the family offers (cross-operation invariant).</summary>
    private async Task<Product> RequirePlanAsync(string handle, CancellationToken ct)
    {
        var found = await FindProductAsync(handle, ct);
        if (found.Product != null) return found.Product;
        if (!found.Complete)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "The plan list is incomplete; try again later.");
        throw new SubscriptionException(HttpStatusCode.BadRequest, $"Unknown plan '{handle}'.");
    }

    private async Task<(Product? Product, bool Complete)> FindProductAsync(string handle, CancellationToken ct)
    {
        var family = "handle:" + _settings.ProductFamilyHandle;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest { ProductFamilyId = family, Page = page, PerPage = PageSize },
                cancellationToken: ct);
            var match = products.Select(x => x.Product)
                .FirstOrDefault(p => p?.Handle == handle && p.ArchivedAt == null);
            if (match != null) return (match, true);
            if (products.Count < PageSize) return (null, true);
        }
        return (null, false);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // only a 404 means "no such customer"; anything else is an error
        }
    }

    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(subscriber.Reference, ct);
        if (existing?.Id is int id) return id;

        if (string.IsNullOrWhiteSpace(subscriber.Email))
            throw new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                "The account has no email address, so a billing customer cannot be created.");

        var (first, last) = DeriveNames(subscriber);
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first,
                        LastName = last,
                        Email = subscriber.Email,
                        Reference = subscriber.Reference,
                    },
                },
            }, WriteOptions, ct);
            if (created.Customer.Id is int newId) return newId;
        }
        catch (Exception ex) when (ex is ApiException<CreateCustomerError> || ex is SdkConnectionException
                                   || ex is ResponseDeserializationException)
        {
            // Refused ("exists") or outcome unknown: the customer read settles it.
            var again = await FindCustomerAsync(subscriber.Reference, ct);
            if (again?.Id is int againId) return againId;
            throw;
        }
        var reread = await FindCustomerAsync(subscriber.Reference, ct);
        return reread?.Id ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing customer could not be confirmed.");
    }

    private static (string First, string Last) DeriveNames(Subscriber s)
    {
        var source = !string.IsNullOrWhiteSpace(s.Email) ? s.Email!.Split('@')[0] : s.UserName ?? "";
        var parts = source.Split(new[] { '.', '_', '-', ' ', '+' }, StringSplitOptions.RemoveEmptyEntries);
        string Cap(string x) => char.ToUpperInvariant(x[0]) + x.Substring(1);
        var first = parts.Length > 0 ? Cap(parts[0]) : "Customer";
        var last = parts.Length > 1 ? Cap(string.Join(" ", parts.Skip(1))) : "User";
        return (first, last);
    }

    private async Task<List<Subscription>> ListOwnedAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        if (response.Count >= MaxCustomerSubscriptions)
            throw new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Subscription list may be incomplete.");
        return response.Select(r => r.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> FindLiveOnPlanAsync(int customerId, string handle, CancellationToken ct)
        => (await ListOwnedAsync(customerId, ct)).FirstOrDefault(s => IsLive(s) && HasHandle(s, handle));

    private async Task<Subscription> RequireOwnedAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var notFound = new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
        var customer = await FindCustomerAsync(subscriber.Reference, ct);
        if (customer?.Id is not int customerId) throw notFound;
        var owned = (await ListOwnedAsync(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
        return owned ?? throw notFound;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return response.Subscription;
    }

    /// <summary>
    /// Runs a write once. On a dropped connection/timeout/unreadable 2xx, or a 422 refusal, the proof read decides:
    /// a match is the success; no match keeps the error (unknown outcome for transport failures).
    /// </summary>
    private async Task<Subscription> WriteAsync(string operation, Func<Task<Subscription?>> write,
        Func<Task<Subscription?>> proof, CancellationToken ct)
    {
        try
        {
            return await write() ?? throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing returned no subscription.");
        }
        catch (Exception ex) when (IsAmbiguous(ex) || IsUnprocessable(ex))
        {
            _logger.LogWarning(ex, "{Operation} did not complete cleanly (status {Status}); reading back", operation, (ex as ApiException)?.StatusCode);
            var found = await proof();
            if (found != null) return found;
            if (IsAmbiguous(ex))
                throw new SubscriptionException(HttpStatusCode.GatewayTimeout,
                    "The outcome of the request is unknown; check your subscriptions before retrying.", ex);
            throw;
        }
    }

    private static bool IsAmbiguous(Exception ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    private static bool IsUnprocessable(Exception ex) => ex is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity };

    // ---------- error boundary ----------

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var body = ex switch
        {
            ApiException<RawError> raw => Truncate(raw.Error.ReadAsString()),
            _ => null,
        };
        _logger.LogWarning(ex, "Maxio answered {Status}: {Body}", (int)ex.StatusCode, body);

        string[]? messages = ex switch
        {
            ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m) => m.Errors.ToArray(),
            ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m) => m.Errors.ToArray(),
            _ => null,
        };

        var status = (int)ex.StatusCode;
        return status switch
        {
            401 or 403 => new SubscriptionException(HttpStatusCode.BadGateway, "Billing is unavailable.", ex),
            429 => new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing is busy; try again shortly.", ex),
            404 => new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.", ex),
            422 => new SubscriptionException(HttpStatusCode.UnprocessableEntity,
                messages is { Length: > 0 } ? string.Join("; ", messages) : "Billing refused the request.", ex),
            >= 400 and < 500 => new SubscriptionException(HttpStatusCode.BadGateway, "Billing rejected the request.", ex),
            _ => new SubscriptionException(HttpStatusCode.BadGateway, "Billing is unavailable.", ex),
        };

        static string? Truncate(string? s) => s is { Length: > 500 } ? s.Substring(0, 500) : s;
    }

    private CancellationTokenSource Budget(CancellationToken ct, bool linkRequest = true)
    {
        var cts = linkRequest ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return cts;
    }

    // ---------- mapping ----------

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static bool HasHandle(Subscription s, string handle) => s.Product?.Handle == handle;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
