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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Maxio Advanced Billing backed subscription service. Maxio is the system of record; nothing is stored locally.</summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PlansPerPage = 200;
    private const int PlansMaxPages = 10;

    // Every write passes this: the SDK never resends it.
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly StripedTurns _turns;
    private readonly ILogger<MaxioSubscriptionService> _log;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        StripedTurns turns, ILogger<MaxioSubscriptionService> log)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _log = log;
    }

    // ---------- public operations ----------

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        Bounded(true, ct, t => ReadPlansAsync(t));

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(Caller caller, CancellationToken ct) =>
        Bounded(true, ct, async t =>
        {
            var customerId = await FindCustomerIdAsync(caller.Reference, t);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await OwnedSubscriptionsAsync(customerId.Value, t);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct) =>
        Bounded(false, ct, t => _turns.TakeAsync(caller.Reference, async () =>
        {
            await RequirePlanAsync(planHandle, t);
            var customerId = await EnsureCustomerAsync(caller, t);

            // A repeat (double click): already holding a live subscription to this plan is the answer.
            var existing = FindLiveOnPlan(await OwnedSubscriptionsAsync(customerId, t), planHandle);
            if (existing != null)
            {
                _log.LogInformation("Subscribe repeat: subscription {SubscriptionId} already live on {Plan}", existing.Id, planHandle);
                return ToDto(existing);
            }

            Subscription? created;
            try
            {
                var resp = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = planHandle, CustomerId = customerId, PaymentCollectionMethod = CollectionMethodOrNull() }
                    }
                }, requestOptions: WriteOptions, cancellationToken: t);
                created = resp.Subscription;
            }
            catch (SdkConnectionException ex)
            {
                // Outcome unknown: the write may have landed. One read settles it.
                var found = FindLiveOnPlan(await OwnedSubscriptionsAsync(customerId, t), planHandle);
                if (found != null) return ToDto(found);
                throw Unknown(ex);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                var errors = ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : Array.Empty<string>();
                throw Refused(ex.StatusCode, errors, ex);
            }
            catch (Exception ex) when (ex is ApiException or AuthSchemeException)
            {
                throw Translate(ex);
            }

            if (created?.Id is not int id) throw new SubscriptionException(502, "Billing provider returned no subscription.");
            _log.LogInformation("Subscription {SubscriptionId} created on {Plan}", id, planHandle);
            return ToDto(await ReadBackAsync(id, created, t));
        }, t));

    public Task<SubscriptionDto> SwitchAsync(Caller caller, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(false, ct, t => _turns.TakeAsync(caller.Reference, async () =>
        {
            var sub = await RequireOwnedAsync(caller, subscriptionId, t);
            if (!IsLive(sub)) throw new SubscriptionException(409, "The subscription is not active and cannot be switched.");
            await RequirePlanAsync(planHandle, t);

            if (sub.Product?.Handle == planHandle)
            {
                _log.LogInformation("Switch repeat: subscription {SubscriptionId} already on {Plan}", subscriptionId, planHandle);
                return ToDto(sub);
            }

            try
            {
                var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                    }
                }, requestOptions: WriteOptions, cancellationToken: t);
                _log.LogInformation("Subscription {SubscriptionId} switched to {Plan}", subscriptionId, planHandle);
                return ToDto(await ReadBackAsync(subscriptionId, resp.Subscription, t));
            }
            catch (SdkConnectionException ex)
            {
                var now = await TryReadAsync(subscriptionId, t);
                if (now != null && now.Product?.Handle == planHandle && IsLive(now)) return ToDto(now);
                throw Unknown(ex);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                var errors = ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : Array.Empty<string>();
                throw Refused(ex.StatusCode, errors, ex);
            }
            catch (Exception ex) when (ex is ApiException or AuthSchemeException)
            {
                throw Translate(ex);
            }
        }, t));

    public Task<SubscriptionDto> CancelAsync(Caller caller, int subscriptionId, CancellationToken ct) =>
        Bounded(false, ct, t => _turns.TakeAsync(caller.Reference, async () =>
        {
            var sub = await RequireOwnedAsync(caller, subscriptionId, t);
            if (sub.State == SubscriptionState.Canceled) return ToDto(sub);

            try
            {
                var resp = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    requestOptions: WriteOptions, cancellationToken: t);
                _log.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
                return ToDto(await ReadBackAsync(subscriptionId, resp.Subscription, t));
            }
            catch (Exception ex) when (ex is SdkConnectionException or ApiException<CancelSubscriptionError>)
            {
                // Dropped call, or a refusal such as "already canceled": the record's state is the answer.
                var now = await TryReadAsync(subscriptionId, t);
                if (now?.State == SubscriptionState.Canceled) return ToDto(now);
                if (ex is SdkConnectionException conn) throw Unknown(conn);
                var api = (ApiException<CancelSubscriptionError>)ex;
                var errors = api.Error.TryGetCancelSubscriptionErrorResponse(out var m) ? DescribeCancelError(m) : Array.Empty<string>();
                throw Refused(api.StatusCode, errors, api);
            }
            catch (Exception ex) when (ex is ApiException or AuthSchemeException)
            {
                throw Translate(ex);
            }
        }, t));

    // ---------- plan catalog ----------

    private async Task<PlanCatalog> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        try
        {
            for (var page = 1; page <= PlansMaxPages; page++)
            {
                var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle.Trim(),
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct);

                foreach (var p in items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle)))
                {
                    plans.Add(new PlanDto(p!.Handle!, p.Name ?? p.Handle!, p.Description,
                        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value));
                }
                if (items.Count < PlansPerPage) { complete = true; break; }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new SubscriptionException(502, "Configured product family was not found at the billing provider.", inner: ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
        return new PlanCatalog(plans, complete);
    }

    private async Task RequirePlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required.");
        var catalog = await ReadPlansAsync(ct);
        if (catalog.Plans.Any(p => p.Handle == planHandle)) return;
        if (!catalog.IsComplete)
            throw new SubscriptionException(502, "The plan list could not be fully read; try again.");
        throw new SubscriptionException(422, $"'{planHandle}' is not an available subscription plan.");
    }

    // ---------- customers & ownership ----------

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = resp.Customer;
            if (c?.Id is int id && string.Equals(c.Reference, reference, StringComparison.OrdinalIgnoreCase)) return id;
            return null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(Caller caller, CancellationToken ct)
    {
        var id = await FindCustomerIdAsync(caller.Reference, ct);
        if (id != null) return id.Value;

        var (first, last) = SplitName(caller.Email);
        try
        {
            var resp = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = first, LastName = last, Email = caller.Email, Reference = caller.Reference
                    }
                }
            }, requestOptions: WriteOptions, cancellationToken: ct);
            if (resp.Customer?.Id is int created)
            {
                _log.LogInformation("Maxio customer {CustomerId} created", created);
                return created;
            }
            throw new SubscriptionException(502, "Billing provider returned no customer.");
        }
        catch (Exception ex) when (ex is SdkConnectionException or ApiException<CreateCustomerError>)
        {
            // Dropped call, or a refusal (e.g. reference already exists): the customer record settles it.
            var again = await FindCustomerIdAsync(caller.Reference, ct);
            if (again != null) return again.Value;
            if (ex is SdkConnectionException conn) throw Unknown(conn);
            var api = (ApiException<CreateCustomerError>)ex;
            var errors = api.Error.TryGetCustomerErrorResponseModel(out var m) ? DescribeCustomerErrors(m) : Array.Empty<string>();
            throw Refused(api.StatusCode, errors, api);
        }
        catch (Exception ex) when (ex is ApiException or AuthSchemeException)
        {
            throw Translate(ex);
        }
    }

    private async Task<IReadOnlyList<Subscription>> OwnedSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            var family = _settings.ProductFamilyHandle.Trim();
            return resp.Select(r => r.Subscription)
                .Where(s => s?.Id != null)
                .Where(s => s!.Customer?.Id is null || s.Customer.Id == customerId)
                .Where(s => s!.Product?.ProductFamily?.Handle is null || s.Product.ProductFamily.Handle == family)
                .Select(s => s!).ToList();
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private async Task<Subscription> RequireOwnedAsync(Caller caller, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(caller.Reference, ct);
        if (customerId != null)
        {
            var sub = (await OwnedSubscriptionsAsync(customerId.Value, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (sub != null) return sub;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------- reading back ----------

    private async Task<Subscription?> TryReadAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _log.LogWarning(ex, "Read-back of subscription {SubscriptionId} failed", id);
            return null;
        }
    }

    private async Task<Subscription> ReadBackAsync(int id, Subscription? fallback, CancellationToken ct)
    {
        var read = await TryReadAsync(id, ct) ?? fallback;
        return read ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
    }

    // ---------- helpers ----------

    private CollectionMethod? CollectionMethodOrNull() =>
        string.IsNullOrWhiteSpace(_settings.PaymentCollectionMethod) ? null
            : CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod.Trim().ToLowerInvariant(), out var m) ? m : null;

    private static bool IsLive(Subscription s) =>
        s.State is null ||
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ||
          s.State == SubscriptionState.FailedToCreate || s.State == SubscriptionState.TrialEnded);

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subs, string handle) =>
        subs.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == handle);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name,
        (s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0) / 100m,
        s.State?.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CanceledAt);

    private static (string First, string Last) SplitName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '-', '_', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string x) => char.ToUpperInvariant(x[0]) + x[1..];
        if (parts.Length == 0) return ("Shopper", "Customer");
        if (parts.Length == 1) return (Cap(parts[0]), "Customer");
        return (Cap(parts[0]), string.Join(" ", parts.Skip(1).Select(Cap)));
    }

    private static IReadOnlyList<string> DescribeCustomerErrors(CustomerErrorResponseModel m) =>
        new[] { "The billing provider rejected the customer details." };

    private static IReadOnlyList<string> DescribeCancelError(object _) =>
        new[] { "The billing provider refused the cancellation." };

    private SubscriptionException Unknown(Exception ex)
    {
        _log.LogError(ex, "Billing write outcome unknown ({Type})", ex.GetType().Name);
        return new SubscriptionException(ex is SdkTimeoutException ? 504 : 502,
            "The billing provider did not confirm the change; its outcome is unknown. Check your subscriptions before retrying.", inner: ex);
    }

    private SubscriptionException Refused(HttpStatusCode status, IReadOnlyList<string> errors, Exception ex)
    {
        _log.LogWarning("Billing provider refused request with {Status}: {Errors}", (int)status, string.Join("; ", errors));
        var code = (int)status;
        if (code is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", inner: ex);
        if (code == 429) return new SubscriptionException(503, "Billing provider is busy; try again later.", inner: ex);
        if (code >= 500) return new SubscriptionException(502, "Billing provider error.", inner: ex);
        if (code == 404) return new SubscriptionException(404, "Not found.", inner: ex);
        return new SubscriptionException(422, "The billing provider refused the request.", errors, ex);
    }

    private SubscriptionException Translate(Exception ex)
    {
        switch (ex)
        {
            case SubscriptionException se:
                return se;
            case SdkTimeoutException:
                _log.LogError(ex, "Billing provider timed out");
                return new SubscriptionException(504, "Billing provider timed out.", inner: ex);
            case SdkConnectionException:
                _log.LogError(ex, "Billing provider unreachable");
                return new SubscriptionException(502, "Billing provider unreachable.", inner: ex);
            case AuthSchemeException:
                _log.LogError(ex, "Billing credentials rejected or missing");
                return new SubscriptionException(502, "Billing provider unavailable.", inner: ex);
            case ResponseDeserializationException rde:
                _log.LogError(ex, "Unreadable billing response (status {Status})", (int)rde.StatusCode);
                return new SubscriptionException(502, "The billing provider returned a response that could not be processed.", inner: ex);
            case ApiException api:
                _log.LogWarning("Billing provider answered {Status} on {Method} {Uri}", (int)api.StatusCode, api.Method, api.RequestUri?.AbsolutePath);
                return Refused(api.StatusCode, Array.Empty<string>(), ex);
            default:
                return new SubscriptionException(500, "Unexpected error.", inner: ex);
        }
    }

    /// <summary>
    /// One home for the total budget and the error boundary. Reads also stop when the client hangs up;
    /// writes run on the budget alone so a hang-up never cuts one after the provider may have acted.
    /// </summary>
    private async Task<T> Bounded<T>(bool isRead, CancellationToken requestAborted, Func<CancellationToken, Task<T>> call)
    {
        using var cts = isRead
            ? CancellationTokenSource.CreateLinkedTokenSource(requestAborted)
            : new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested && cts.IsCancellationRequested)
        {
            _log.LogError("Billing call exceeded its {Seconds}s budget", _settings.CallBudgetSeconds);
            throw new SubscriptionException(504, "Billing provider timed out.");
        }
    }
}
