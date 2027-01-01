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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK. Maxio is the system of record: the eShop user name is
/// the Maxio customer reference, and every ownership/plan check is made against Maxio reads.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PLAN_PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 10;
    private const int SUBSCRIPTION_LIST_CAP = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly InFlight _inFlight;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, InFlight inFlight,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _inFlight = inFlight;
        _userManager = userManager;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await Guard(() => ReadPlansAsync(cts.Token));
    }

    private async Task<PlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var seen = new HashSet<int>();
        var complete = false;
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PLAN_PAGE_SIZE,
                }, cancellationToken: ct);

            var added = 0;
            foreach (var p in products.Select(r => r.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) { continue; }
                if (p.Id is int id && !seen.Add(id)) { continue; }
                added++;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (products.Count < PLAN_PAGE_SIZE) { complete = true; break; }
            if (added == 0) { break; }   // no progress: leave the catalog marked incomplete
        }
        return new PlanCatalog(plans, complete);
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var catalog = await ReadPlansAsync(ct);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) { return; }
        if (!catalog.IsComplete)
            throw new SubscriptionException(503, "The plan catalog is temporarily unavailable.");
        throw new SubscriptionException(422, $"Unknown plan '{handle}'.");
    }

    // ------------------------------------------------------------- customer

    private async Task<int?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct);
            return response.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<int> EnsureCustomerAsync(string userName, string email, CancellationToken ct) =>
        _inFlight.Share($"customer:{userName}", async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            cts.CancelAfter(Budget);
            var found = await FindCustomerAsync(userName, cts.Token);
            if (found is int existing) { return existing; }

            var at = userName.IndexOf('@');
            var first = at > 0 ? userName[..at] : userName;
            try
            {
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "eShop user",
                            Email = email,
                            Reference = userName,
                        },
                    },
                }, NoRetry, cts.Token);
                if (created.Customer.Id is int id) { return id; }
                throw new SubscriptionException(502, "Billing provider returned no customer id.");
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var held = await FindCustomerAsync(userName, cts.Token);
                if (held is int id)
                {
                    _logger.LogWarning("Customer create outcome was ambiguous ({Kind}); reconciled by reading the customer.", ex.GetType().Name);
                    return id;
                }
                throw;
            }
        }).WaitAsync(ct);

    // --------------------------------------------------------------- reads

    private async Task<List<SubscriptionResponse>> ListHeldAsync(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)).ToList();

    public async Task<MySubscriptions> ListMineAsync(string userName, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await Guard(async () =>
        {
            var customerId = await FindCustomerAsync(userName, cts.Token);
            if (customerId is null) { return new MySubscriptions([], false); }
            var held = await ListHeldAsync(customerId.Value, cts.Token);
            var items = held.Where(h => h.Subscription is not null).Select(h => ToDto(h.Subscription!)).ToList();
            return new MySubscriptions(items, held.Count >= SUBSCRIPTION_LIST_CAP);
        });
    }

    // ----------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _options.DefaultPlanHandle ?? "eshop-pro" : planHandle.Trim();
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionException(422, "The account has no email address; a billing customer cannot be created.");

        return await Guard(async () =>
        {
            using (var check = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                check.CancelAfter(Budget);
                await RequireOfferedPlanAsync(handle, check.Token);
            }
            var customerId = await EnsureCustomerAsync(userName, email, ct);
            return await _inFlight.Share($"subscribe:{userName}:{handle}", () => SubscribeCoreAsync(customerId, handle)).WaitAsync(ct);
        });
    }

    private async Task<SubscriptionDto> SubscribeCoreAsync(int customerId, string handle)
    {
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;

        var held = await FindLiveOnPlan(customerId, handle, ct);
        if (held is not null) { return held; }

        try
        {
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = CollectionMethodFor(_options.PaymentCollectionMethod),
                    },
                },
            }, NoRetry, ct);
            return ToDto(created.Subscription);
        }
        catch (Exception ex) when (IsAmbiguous(ex))
        {
            var after = await FindLiveOnPlan(customerId, handle, ct);
            if (after is not null)
            {
                _logger.LogWarning("Subscribe outcome was ambiguous ({Kind}); reconciled by reading held subscriptions.", ex.GetType().Name);
                return after;
            }
            throw;
        }
    }

    private async Task<SubscriptionDto?> FindLiveOnPlan(int customerId, string handle, CancellationToken ct)
    {
        var held = await ListHeldAsync(customerId, ct);
        var match = held.Select(h => h.Subscription)
            .FirstOrDefault(s => s is not null && IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));
        return match is null ? null : ToDto(match);
    }

    // -------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct)
    {
        var handle = planHandle.Trim();
        return await Guard(async () =>
        {
            using (var check = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                check.CancelAfter(Budget);
                await RequireOfferedPlanAsync(handle, check.Token);
            }
            return await _inFlight.Share($"switch:{userName}:{subscriptionId}:{handle}", async () =>
            {
                using var cts = new CancellationTokenSource(Budget);
                var current = await OwnedAsync(userName, subscriptionId, cts.Token);
                if (!IsLive(current))
                    throw new SubscriptionException(409, "The subscription is no longer active and cannot be switched.");
                if (string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal)) { return ToDto(current); }

                try
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle },
                        },
                    }, NoRetry, cts.Token);
                    return ToDto(migrated.Subscription);
                }
                catch (Exception ex) when (IsAmbiguous(ex))
                {
                    var after = await OwnedAsync(userName, subscriptionId, cts.Token);
                    if (string.Equals(after.Product?.Handle, handle, StringComparison.Ordinal) && IsLive(after))
                    {
                        _logger.LogWarning("Switch outcome was ambiguous ({Kind}); reconciled by reading the subscription.", ex.GetType().Name);
                        return ToDto(after);
                    }
                    throw;
                }
            }).WaitAsync(ct);
        });
    }

    // -------------------------------------------------------------- cancel

    public async Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        return await Guard(() => _inFlight.Share($"cancel:{userName}:{subscriptionId}", async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            var current = await OwnedAsync(userName, subscriptionId, cts.Token);
            if (!IsLive(current)) { return ToDto(current); }

            try
            {
                var canceled = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() },
                }, cancellationToken: cts.Token);
                return ToDto(canceled.Subscription);
            }
            catch (Exception ex) when (IsAmbiguous(ex))
            {
                var after = await OwnedAsync(userName, subscriptionId, cts.Token);
                if (!IsLive(after))
                {
                    _logger.LogWarning("Cancel outcome was ambiguous ({Kind}); reconciled by reading the subscription.", ex.GetType().Name);
                    return ToDto(after);
                }
                throw;
            }
        }).WaitAsync(ct));
    }

    // ----------------------------------------------------------- ownership

    /// <summary>The subscription, provided it belongs to the caller's own Maxio customer; 404 otherwise.</summary>
    private async Task<Subscription> OwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerAsync(userName, ct) ?? throw NotFound();
        var held = await ListHeldAsync(customerId, ct);
        var match = held.Select(h => h.Subscription).FirstOrDefault(s => s?.Id == subscriptionId);
        if (match is not null) { return match; }

        if (held.Count >= SUBSCRIPTION_LIST_CAP)
        {
            // The list may be cut short: confirm ownership directly instead of assuming absence.
            try
            {
                var read = await _client.Subscriptions.ReadSubscription(
                    new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
                if (read.Subscription?.Customer?.Id == customerId) { return read.Subscription; }
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }
        throw NotFound();

        static SubscriptionException NotFound() => new(404, "Subscription not found.");
    }

    // ------------------------------------------------------------- helpers

    private static CollectionMethod CollectionMethodFor(string? configured) =>
        string.IsNullOrWhiteSpace(configured)
            ? CollectionMethod.Remittance
            : CollectionMethod.TryGetKnownValue(configured.Trim().ToLowerInvariant(), out var known) && known is not null
                ? known
                : throw new InvalidOperationException($"Maxio:PaymentCollectionMethod '{configured}' is not a known collection method.");

    private static bool IsLive(Subscription s) =>
        s.State is null || !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static bool IsAmbiguous(Exception ex) => ex switch
    {
        SdkConnectionException => true,
        ResponseDeserializationException => true,
        ApiException api => api.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.NotFound,
        _ => false,
    };

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents;
        var state = s.State?.Value ?? "unknown";
        return new SubscriptionDto(
            s.Id ?? 0,
            s.Product?.Handle,
            s.Product?.Name,
            cents,
            cents / 100m,
            s.Product?.Interval,
            s.Product?.IntervalUnit?.Value,
            state,
            IsLive(s),
            s.NextAssessmentAt,
            s.CanceledAt);
    }

    /// <summary>Converts every SDK failure into a <see cref="SubscriptionException"/> with a caller-safe message.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (ApiException ex) { throw Translate(ex); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Billing provider timed out.");
            throw new SubscriptionException(504, "The billing provider did not answer in time. Check your subscriptions before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Billing provider unreachable.");
            throw new SubscriptionException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials are missing or were refused.");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Describe(ex);
        _logger.LogWarning("Billing provider answered {Status}: {Detail}", status, detail);
        if (ex is ResponseDeserializationException)
            return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        if (status is 401 or 403) return new SubscriptionException(502, "The billing provider is unavailable.", ex);
        if (status == 429) return new SubscriptionException(503, "The billing provider is busy; try again shortly.", ex);
        if (status >= 400 && status < 500) return new SubscriptionException(status, detail, ex);
        return new SubscriptionException(502, "The billing provider failed to process the request.", ex);
    }

    private static string Describe(ApiException ex)
    {
        static string Join(ErrorListResponseModel? m) => m is null ? "" : string.Join("; ", m.Errors);
        var text = ex switch
        {
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m) : "",
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? Join(m) : "",
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                && c.TryGetErrorListResponseModel(out var m) ? Join(m) : "",
            _ => "",
        };
        return string.IsNullOrWhiteSpace(text) ? $"The billing provider rejected the request ({(int)ex.StatusCode})." : text;
    }
}
