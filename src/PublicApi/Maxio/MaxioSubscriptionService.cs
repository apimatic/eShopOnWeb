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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioSubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(BillingUser user, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(BillingUser user, CancellationToken ct);
}

/// <summary>
/// Maxio is the system of record: nothing is persisted locally. Customer and subscription are keyed by
/// references derived from the eShopOnWeb user id, so a repeat, a race or a restart re-finds them.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PER_PAGE = 100;
    private const int MAX_PAGES = 20;
    // States in which a subscription no longer holds its plan.
    private static readonly HashSet<string> EndedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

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

    private static string CustomerKey(BillingUser u) => $"eshop-user:{u.Id}";
    private static string SubscriptionKey(BillingUser u, string plan) => $"eshop-sub:{u.Id}:{plan}";

    // Reads are bounded by the call budget AND the caller going away.
    private CancellationTokenSource ReadBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        return cts;
    }

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        return await Guard(() => ReadPlans(cts.Token));
    }

    private async Task<PlanList> ReadPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);

            plans.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null).Select(p => ToPlan(p!)));
            if (items.Count < PER_PAGE)
            {
                complete = true;
                break;
            }
        }
        return new PlanList(plans, complete);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(BillingUser user, CancellationToken ct)
    {
        using var cts = ReadBudget(ct);
        return await Guard(async () =>
        {
            var customer = await FindCustomer(CustomerKey(user), cts.Token);
            if (customer?.Id is null)
            {
                return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            }

            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: cts.Token);

            return (IReadOnlyList<SubscriptionDto>)subs.Select(s => s.Subscription)
                .Where(s => s?.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle)
                .Select(s => ToSubscription(s!))
                .ToList();
        });
    }

    public async Task<SubscriptionDto> SubscribeAsync(BillingUser user, string? planHandle, CancellationToken ct)
    {
        // The write must not be cut by the caller hanging up (a retry would then find the record), so the
        // whole subscribe runs on the call budget alone; ct only gates the start.
        ct.ThrowIfCancellationRequested();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        var token = cts.Token;

        return await Guard(async () =>
        {
            // Invariant: the plan must be one this application offers (a non-archived plan of the family).
            var offered = await ReadPlans(token);
            planHandle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle;
            if (string.IsNullOrWhiteSpace(planHandle))
            {
                if (offered.Plans.Count == 1)
                {
                    planHandle = offered.Plans[0].Handle;
                }
                else
                {
                    throw new MaxioException(400, "planHandle is required.");
                }
            }
            var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw new MaxioException(404, $"Plan '{planHandle}' is not offered.");
            }
            if (plan.RequiresPaymentMethod)
            {
                throw new MaxioException(422, $"Plan '{planHandle}' requires a payment method, which this API does not capture.");
            }

            var customerKey = CustomerKey(user);
            var customer = await _converge.Once(customerKey,
                ct2 => FindCustomer(customerKey, ct2),
                async ct2 =>
                {
                    var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user.FirstName,
                                LastName = user.LastName,
                                Email = user.Email,
                                Reference = customerKey,
                            }
                        }
                    }, new RequestOptions { MaxRetries = 0 }, ct2);
                    _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}", created.Customer?.Id, customerKey);
                    return created.Customer!;
                }, token);

            if (customer.Id is null)
            {
                throw new MaxioException(502, "Billing provider returned a customer without an id.");
            }
            var customerId = customer.Id.Value;

            var subKey = SubscriptionKey(user, planHandle!);
            var subscription = await _converge.Once(subKey,
                ct2 => FindExistingSubscription(customerId, subKey, planHandle!, ct2),
                async ct2 =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = subKey,
                                PaymentCollectionMethod = CollectionMethodFor(_settings.PaymentCollectionMethod),
                            }
                        }
                    }, new RequestOptions { MaxRetries = 0 }, ct2);
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} for reference {Reference}", created.Subscription?.Id, subKey);
                    return created.Subscription!;
                }, token);

            return ToSubscription(subscription);
        });
    }

    // ---- finds -------------------------------------------------------------------------------

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer is { } c && c.Reference == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindExistingSubscription(
        int customerId, string reference, string planHandle, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            if (r.Subscription is { } s && s.Reference == reference)
            {
                return s;
            }
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }

        // Subscription-reference uniqueness at the provider is not guaranteed: also look at the customer's
        // own subscriptions for this reference, or a live subscription to the same plan.
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all.Select(x => x.Subscription).FirstOrDefault(s => s != null &&
            (s.Reference == reference ||
             (s.Product?.Handle == planHandle && s.State != null && !EndedStates.Contains(s.State.Value))));
    }

    internal static CollectionMethod CollectionMethodFor(string? configured) =>
        (configured?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "remittance" => CollectionMethod.Remittance,
            "automatic" => CollectionMethod.Automatic,
            "prepaid" => CollectionMethod.Prepaid,
            "invoice" => CollectionMethod.Invoice,
            _ => throw new InvalidOperationException($"Maxio:PaymentCollectionMethod '{configured}' is not one of automatic, remittance, prepaid, invoice."),
        };

    // ---- mapping -----------------------------------------------------------------------------

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        RequiresPaymentMethod = p.RequireCreditCard == true,
    };

    private static SubscriptionDto ToSubscription(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        Id = s.Id,
        Reference = s.Reference,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = s.ProductPriceInCents / 100m,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        State = s.State?.Value,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
    };

    // ---- error boundary ----------------------------------------------------------------------

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Refusal(ex, null);
        }
        catch (ApiException ex)
        {
            // typed-error operations and ResponseDeserializationException; detail is read where the type is known
            throw Refusal(ex, DescribeTyped(ex));
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new MaxioException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new MaxioException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new MaxioException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string? DescribeTyped(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> s when s.Error.TryGetErrorListResponse1(out var e) && e.Errors != null
            => string.Join("; ", e.Errors),
        // A customer refusal (422 CustomerErrorResponse1) is reported generically; field detail stays in the log.
        _ => null,
    };

    private MaxioException Refusal(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Path}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);
        // 401/403/429 concern our credentials/quota; 5xx and unreadable bodies are provider trouble: not the caller's fault.
        if (status is 401 or 403) return new MaxioException(502, "The billing provider is unavailable.", ex);
        if (status == 429) return new MaxioException(503, "The billing provider is busy; try again shortly.", ex);
        if (status is >= 400 and < 500)
        {
            return new MaxioException(422, string.IsNullOrEmpty(detail) ? "The billing provider refused the request." : $"The billing provider refused the request: {detail}", ex);
        }
        return new MaxioException(502, "The billing provider failed to process the request.", ex);
    }
}
