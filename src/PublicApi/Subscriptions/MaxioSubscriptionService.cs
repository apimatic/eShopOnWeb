using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The only place that talks to Maxio. Every SDK failure leaves here as a <see cref="BillingException"/>.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25; // runaway guard; hitting it sets PlanList.Truncated
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    // Maxio allows 4 concurrent calls per site; stay at or below that.
    private static readonly SemaphoreSlim Concurrency = new(4, 4);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    public string? DefaultPlanHandle => string.IsNullOrWhiteSpace(_settings.DefaultPlanHandle) ? null : _settings.DefaultPlanHandle;

    // ---------------------------------------------------------------- plans

    public Task<PlanList> ListPlansAsync(CancellationToken requestAborted) =>
        Bounded(ReadBudget, requestAborted, ListPlansCore);

    private async Task<PlanList> ListPlansCore(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                if (p.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanInfo(p.Handle, p.Name, p.Description, p.PriceInCents, FormatCents(p.PriceInCents),
                    p.Interval, p.IntervalUnit?.Value));
            }
            if (items.Count < PER_PAGE) break;
        }
        return new PlanList(plans, truncated);
    }

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionInfo> SubscribeAsync(string userId, string email, string planHandle)
    {
        // A write runs on its own budget, never on the caller's abort token: a hang-up must not cut it
        // after Maxio may have acted - the retry then finds the record.
        return Bounded(WriteBudget, CancellationToken.None, async ct =>
        {
            // Cross-operation invariant: the handle must be one the plan list offers.
            var plans = await ListPlansCore(ct);
            if (plans.Truncated)
                throw new BillingException(503, "Plan catalog could not be fully verified; try again later.");
            if (plans.Plans.All(p => !string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
                throw new BillingException(400, $"Unknown plan '{planHandle}'.");

            await _converge.Once("cust:" + userId,
                c => FindCustomer(userId, c),
                c => CreateCustomer(userId, email, c), ct);

            var reference = $"eshop-sub:{userId}:{planHandle}";
            var sub = await _converge.Once("sub:" + reference,
                async c => Live(await FindSubscription(reference, c)),
                c => CreateSubscription(userId, reference, planHandle, c), ct);

            _logger.LogInformation("Subscription {SubscriptionId} for plan {Plan} is {State}", sub.Id, planHandle, sub.State?.Value);
            return ToInfo(sub);
        });
    }

    private static Subscription? Live(Subscription? s) =>
        s is null || s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? null : s;

    private async Task<Customer?> FindCustomer(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            return string.Equals(r.Customer.Reference, userId, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomer(string userId, string email, CancellationToken ct)
    {
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "eShopOnWeb", // eShop users carry no name; Maxio requires one
                    Email = email,
                    Reference = userId,
                },
            },
        }, cancellationToken: ct);
        return r.Customer;
    }

    private async Task<Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            var s = r.Subscription;
            return s is not null && string.Equals(s.Reference, reference, StringComparison.Ordinal) ? s : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscription(string userId, string reference, string planHandle, CancellationToken ct)
    {
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = planHandle,
                CustomerReference = userId,
                Reference = reference,
                PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod),
            },
        };
        var r = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
    }

    private static CollectionMethod CollectionMethodFor(string? configured) =>
        !string.IsNullOrWhiteSpace(configured) && CollectionMethod.TryGetKnownValue(configured, out var known) && known is not null
            ? known : CollectionMethod.Remittance;

    // ------------------------------------------------------- my subscriptions

    public Task<IReadOnlyList<SubscriptionInfo>> ListForUserAsync(string userId, CancellationToken requestAborted) =>
        Bounded<IReadOnlyList<SubscriptionInfo>>(ReadBudget, requestAborted, async ct =>
        {
            var customer = await FindCustomer(userId, ct);
            if (customer?.Id is not int id) return Array.Empty<SubscriptionInfo>();
            var items = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
            return items.Select(i => i.Subscription)
                .Where(s => s is not null &&
                            string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal))
                .Select(s => ToInfo(s!))
                .ToList();
        });

    // ---------------------------------------------------------------- helpers

    private static SubscriptionInfo ToInfo(Subscription s) =>
        new(s.Id?.ToString(), s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents ?? s.Product?.PriceInCents,
            FormatCents(s.ProductPriceInCents ?? s.Product?.PriceInCents), s.State?.Value,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);

    private static string? FormatCents(long? cents) =>
        cents is null ? null : (cents.Value / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>One home for the total budget and the SDK-failure to BillingException translation.</summary>
    private async Task<T> Bounded<T>(TimeSpan budget, CancellationToken abort, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(abort);
        cts.CancelAfter(budget);
        try
        {
            await Concurrency.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!abort.IsCancellationRequested)
        {
            throw new BillingException(503, "Billing is busy; try again.");
        }
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponse1: e => string.Join("; ", e.Errors),
                otherwise: raw => raw.ReadAsString());
            throw Map(ex, detail);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponse1: e => e.Errors?.ToString() ?? "invalid customer",
                otherwise: raw => raw.ReadAsString());
            throw Map(ex, detail);
        }
        catch (ApiException<RawError> ex) { throw Map(ex, ex.Error.ReadAsString()); }
        catch (ApiException ex) { throw Map(ex, null); } // other typed errors and ResponseDeserializationException
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!abort.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio call exceeded its {Budget} budget", budget);
            throw new BillingException(504, "Billing provider did not answer in time.", ex);
        }
        finally
        {
            Concurrency.Release();
        }
    }

    private BillingException Map(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri,
            detail is { Length: > 300 } ? detail[..300] : detail);
        // 401/403/429 are about OUR credentials/quota, not the caller's request.
        if (status is 401 or 403) return new BillingException(502, "Billing provider unavailable.", ex);
        if (status == 429) return new BillingException(503, "Billing temporarily unavailable.", ex);
        if (status is 409 or 422)
            return new BillingException(status, string.IsNullOrWhiteSpace(detail) ? "Request refused by billing provider." : detail!, ex);
        if (status is >= 400 and < 500)
            return new BillingException(status == 404 ? 404 : 400, "Request refused by billing provider.", ex);
        return new BillingException(502, "Billing provider error.", ex);
    }
}
