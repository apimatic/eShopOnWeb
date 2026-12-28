using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mx = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Maxio is the system of record: nothing is stored locally. Every write is settled against
/// Maxio's own record (see <see cref="Converge"/>), so a repeat, a race or a dropped connection
/// ends in the same success.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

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

    // ---------- public operations ----------

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(c => LoadPlans(c), ct, isWrite: false);

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Bounded<IReadOnlyList<SubscriptionDto>>(async c =>
        {
            var reference = Normalize(userName);
            var customer = await FindCustomer(reference, c);
            if (customer?.Id is not { } customerId) return Array.Empty<SubscriptionDto>();
            var all = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: c);
            return all.Select(r => r.Subscription)
                .Where(s => s is { Product: not null } && InFamily(s))
                .Select(s => ToDto(s!))
                .ToList();
        }, ct, isWrite: false);

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Bounded(async c =>
        {
            planHandle = planHandle.Trim();
            await EnsurePlanOffered(planHandle, c);

            var reference = Normalize(userName);
            var customer = await EnsureCustomer(reference, c);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing returned a customer without an id.");

            var sub = await _converge.Once<Mx.Subscription>($"sub:{reference}:{planHandle}",
                find: fc => FindLiveSubscription(customerId, planHandle, fc),
                write: async wc =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new Mx.CreateSubscriptionRequest
                            {
                                Subscription = new Mx.CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // Invoice-based collection: no card capture / 3-DS needed (plans do not require a payment method).
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        }, cancellationToken: wc);
                    _logger.LogInformation("Maxio subscription created for plan {Plan}", planHandle);
                    return created.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                },
                IsSettleable, c);
            return ToDto(sub);
        }, ct, isWrite: true);

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Bounded(async c =>
        {
            planHandle = planHandle.Trim();
            await EnsurePlanOffered(planHandle, c);
            var current = await ReadOwned(userName, subscriptionId, c);
            if (IsEnded(current.State))
                throw new SubscriptionException(422, "The subscription is no longer active and cannot be switched.");

            var sub = await _converge.Once<Mx.Subscription>($"switch:{subscriptionId}:{planHandle}",
                find: async fc =>
                {
                    var s = await ReadSubscription(subscriptionId, fc);
                    return s.Product?.Handle == planHandle && !IsEnded(s.State) ? s : null;
                },
                write: async wc =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new Mx.SubscriptionProductMigrationRequest
                            {
                                Migration = new Mx.SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, cancellationToken: wc);
                    _logger.LogInformation("Maxio subscription {Id} switched to {Plan}", subscriptionId, planHandle);
                    return migrated.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                },
                IsSettleable, c);
            return ToDto(sub);
        }, ct, isWrite: true);

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(async c =>
        {
            await ReadOwned(userName, subscriptionId, c);
            var sub = await _converge.Once<Mx.Subscription>($"cancel:{subscriptionId}",
                find: async fc =>
                {
                    var s = await ReadSubscription(subscriptionId, fc);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async wc =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                        cancellationToken: wc);
                    _logger.LogInformation("Maxio subscription {Id} canceled", subscriptionId);
                    return canceled.Subscription ?? throw new SubscriptionException(502, "Billing returned no subscription.");
                },
                IsSettleable, c);
            return ToDto(sub);
        }, ct, isWrite: true);

    // ---------- plans ----------

    private async Task<PlanList> LoadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product))
            {
                if (p.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description,
                    (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value));
            }
            if (items.Count < PerPage) break;
            if (page == MaxPages) truncated = true;
        }
        return new PlanList(plans, truncated);
    }

    private async Task EnsurePlanOffered(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var list = await LoadPlans(ct);
        if (list.Plans.Any(p => p.Handle == planHandle)) return;
        if (list.Truncated)
            throw new SubscriptionException(503, "The plan catalog is too large to verify the requested plan.");
        throw new SubscriptionException(400, $"Plan '{planHandle}' is not offered.");
    }

    // ---------- customers ----------

    private async Task<Mx.Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return r.Customer.Reference == reference ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Mx.Customer> EnsureCustomer(string reference, CancellationToken ct)
    {
        if (!MailAddress.TryCreate(reference, out var mail) || mail.Address != reference)
            throw new SubscriptionException(422, "The account user name must be an email address to be billed.");
        var local = mail.User;
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : first;

        return _converge.Once<Mx.Customer>($"customer:{reference}",
            find: fc => FindCustomer(reference, fc),
            write: async wc => (await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new Mx.CreateCustomerRequest
                    {
                        Customer = new Mx.CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = reference,
                            Reference = reference
                        }
                    }
                }, cancellationToken: wc)).Customer,
            IsSettleable, ct);
    }

    // ---------- subscriptions ----------

    private async Task<Mx.Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return all.Select(r => r.Subscription)
            .FirstOrDefault(s => s?.Product?.Handle == planHandle && !IsEnded(s.State));
    }

    private async Task<Mx.Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct);
            return r.Subscription ?? throw new SubscriptionException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>Reads the subscription and proves it belongs to the caller; otherwise 404 (never reveal others').</summary>
    private async Task<Mx.Subscription> ReadOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(Normalize(userName), ct);
        var sub = await ReadSubscription(subscriptionId, ct);
        if (customer?.Id is null || sub.Customer?.Id != customer.Id || !InFamily(sub))
            throw new SubscriptionException(404, "Subscription not found.");
        return sub;
    }

    private bool InFamily(Mx.Subscription? s) =>
        string.Equals(s?.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle?.Trim(), StringComparison.Ordinal);

    private static bool IsEnded(SubscriptionState? s) =>
        s is { } v && (v == SubscriptionState.Canceled || v == SubscriptionState.Expired
                       || v == SubscriptionState.FailedToCreate || v == SubscriptionState.TrialEnded);

    private static SubscriptionDto ToDto(Mx.Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents is { } c ? c / 100m : null,
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private static string Normalize(string userName) => userName.Trim().ToLowerInvariant();

    // ---------- budget + error translation ----------

    private static bool IsSettleable(Exception ex) =>
        ex is SdkConnectionException || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 };

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool isWrite)
    {
        // A write runs on the budget alone so a hang-up never cuts it after Maxio may have acted.
        using var cts = isWrite ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested && !isWrite) throw;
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
                var detail = Describe(api);
                if (status >= 500 || status is 401 or 403 or 429)
                    _logger.LogError("Maxio refused the call with {Status}: {Detail}", status, detail);
                else
                    _logger.LogWarning("Maxio rejected the call with {Status}: {Detail}", status, detail);
                return status switch
                {
                    422 => new SubscriptionException(422, detail ?? "The billing system rejected the request.", ex),
                    404 => new SubscriptionException(404, "Not found.", ex),
                    409 => new SubscriptionException(409, "The billing system reports a conflict.", ex),
                    429 => new SubscriptionException(503, "Billing is temporarily unavailable.", ex),
                    _ => new SubscriptionException(502, "The billing system could not process the request.", ex)
                };
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio connection failure with no recorded outcome");
                return new SubscriptionException(503, "The billing system did not answer; please retry.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new SubscriptionException(502, "The billing system is misconfigured.", ex);
            case OperationCanceledException:
                _logger.LogWarning("Billing call exceeded its {Budget}s budget", Budget.TotalSeconds);
                return new SubscriptionException(503, "The billing system did not answer in time; please retry.", ex);
            default:
                _logger.LogError(ex, "Unexpected billing failure");
                return new SubscriptionException(500, "Unexpected billing failure.", ex);
        }
    }

    private static string? Describe(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponseModel(out var m):
                return string.Join("; ", m.Errors);
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var m):
                return m.ToString();
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out var m):
                return m.Errors?.ToString();
            default:
                return null;
        }
    }
}
