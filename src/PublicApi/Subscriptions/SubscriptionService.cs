using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    // Maxio queues beyond 4 concurrent calls per site; stay at the limit.
    private static readonly SemaphoreSlim Gate = new(4, 4);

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

    // ---- plans -----------------------------------------------------------------------------

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return await Guard(() => ReadPlans(cts.Token));
    }

    private async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ReadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var pageNo = page;
            var batch = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = pageNo,
                    PerPage = PerPage,
                }, cancellationToken: ct), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.ToString(),
                });
            }
            if (batch.Count < PerPage) { truncated = false; break; }
        }
        if (truncated) _logger.LogWarning("Plan list for product family hit the {MaxPages}-page ceiling", MaxPages);
        return (plans, truncated);
    }

    // ---- subscribe -------------------------------------------------------------------------

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string userName, string planHandle)
    {
        var userKey = userName.Trim().ToLowerInvariant();
        // The write runs on the call budget alone, so a caller hang-up never cuts it mid-flight.
        using var cts = new CancellationTokenSource(Budget);
        var ct = cts.Token;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        return await Guard(async () =>
        {
            // Cross-operation invariant: the plan must be one this app offers (listed for the family).
            var (plans, truncated) = await ReadPlans(ct);
            var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (truncated)
                    throw new SubscriptionException(503, "The plan list is incomplete; try again later.");
                throw new SubscriptionException(422, $"Unknown plan '{planHandle}'.",
                    details: plans.Select(p => p.Handle).ToList());
            }

            var customerRef = CustomerReference(userKey);
            var (customer, customerCreated) = await _converge.Once<Customer>(customerRef,
                async c => await FindCustomer(customerRef, c),
                async c =>
                {
                    var local = userKey.Split('@')[0];
                    var resp = await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = local,
                                LastName = local,
                                Email = userKey,
                                Reference = customerRef,
                            }
                        }
                    }, cancellationToken: c), c);
                    return resp.Customer;
                }, ct);
            if (!string.Equals(customer.Reference, customerRef, StringComparison.Ordinal))
                throw new SubscriptionException(502, "Billing system returned an unexpected customer.");

            var subRef = SubscriptionReference(userKey, plan.Handle);
            var (sub, subCreated) = await _converge.Once<MaxioAdvancedBilling.Models.Subscription>(subRef,
                async c =>
                {
                    var found = await FindSubscription(subRef, c);
                    return found is not null && string.Equals(found.Reference, subRef, StringComparison.Ordinal) ? found : null;
                },
                async c =>
                {
                    var resp = await Call(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerReference = customerRef,
                                Reference = subRef,
                                // No payment method is captured by this API; bill by invoice (remittance).
                                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                            }
                        }
                    }, cancellationToken: c), c);
                    return resp.Subscription
                        ?? throw new SubscriptionException(502, "Billing system returned an empty subscription.");
                }, ct);

            _logger.LogInformation(
                "Subscribe {Outcome}: user {UserHash} plan {Plan} subscription {SubscriptionId} customerCreated {CustomerCreated} in {Elapsed} ms",
                subCreated ? "created" : "already-existed", Hash(userKey), plan.Handle, sub.Id, customerCreated, sw.ElapsedMilliseconds);

            return (ToDto(sub, plan), subCreated);
        });
    }

    // ---- my subscriptions ------------------------------------------------------------------

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct)
    {
        var userKey = userName.Trim().ToLowerInvariant();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var token = cts.Token;
        return await Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            var customer = await FindCustomer(CustomerReference(userKey), token);
            if (customer?.Id is not int id) return new List<SubscriptionDto>();
            var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: token), token);
            return subs.Where(s => s.Subscription is not null)
                       .Select(s => ToDto(s.Subscription!, null)).ToList();
        });
    }

    // ---- lookups ---------------------------------------------------------------------------

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), ct);
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscription(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static string CustomerReference(string userKey) => "eshop-user:" + userKey;
    private static string SubscriptionReference(string userKey, string plan) => "eshop-sub:" + userKey + ":" + plan;

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s, PlanDto? plan) => new()
    {
        Id = s.Id,
        PlanHandle = s.Product?.Handle ?? plan?.Handle,
        PlanName = s.Product?.Name ?? plan?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents / 100m,
        State = s.State?.ToString(),
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };

    private static async Task<T> Call<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await call(); }
        finally { Gate.Release(); }
    }

    /// <summary>One translation of SDK failures into caller-safe SubscriptionExceptions.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> body)
    {
        try { return await body(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var msgs = ex.Error.TryGetErrorListResponse1(out var list) ? list.Errors : null;
            throw Translate(ex, msgs);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex, IReadOnlyList<string>? messages)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused {Method} {Path} with {Status}: {Messages}",
            ex.Method, ex.RequestUri?.AbsolutePath, status, messages is null ? "" : string.Join("; ", messages));
        return status switch
        {
            422 => new SubscriptionException(422, "The billing system rejected the request.", ex, messages),
            401 or 403 => new SubscriptionException(502, "The billing system is unavailable.", ex),
            429 => new SubscriptionException(503, "Temporarily unavailable, try again shortly.", ex, retryAfterSeconds: 5),
            404 => new SubscriptionException(502, "The billing system is misconfigured.", ex),
            >= 400 and < 500 => new SubscriptionException(422, "The billing system rejected the request.", ex, messages),
            _ => new SubscriptionException(502, "The billing system failed.", ex),
        };
    }
}
