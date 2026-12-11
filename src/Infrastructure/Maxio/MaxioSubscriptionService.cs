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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Maxio Advanced Billing is the system of record; nothing is stored locally.</summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private const string ReferencePrefix = "eshop-user:";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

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

    public async Task<PlanListResult> ListPlansAsync(CancellationToken ct)
    {
        try
        {
            return await Bounded(c => ReadPlansAsync(c), ct, linkCaller: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "list plans");
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.InvalidRequest, "A plan handle is required.");
        planHandle = planHandle.Trim();
        var reference = ReferenceFor(subscriber.UserName);

        try
        {
            // The write runs on the call budget alone: a caller hanging up must not cut a write in flight.
            return await Bounded(async c =>
            {
                // Invariant: the plan must be one the product family currently offers.
                var offered = await ReadPlansAsync(c);
                var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
                if (plan is null)
                {
                    if (!offered.IsComplete)
                        throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan could not be confirmed; try again later.");
                    throw new SubscriptionException(SubscriptionFailure.PlanNotOffered,
                        $"Plan '{planHandle}' is not offered. Offered plans: {string.Join(", ", offered.Plans.Select(p => p.Handle))}.");
                }

                var customer = await _converge.Once("customer:" + reference,
                    find: t => FindCustomerAsync(reference, t),
                    write: t => CreateCustomerAsync(reference, subscriber, t),
                    c);
                var customerId = customer.Customer.Id
                    ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing provider returned a customer without an id.");

                var sub = await _converge.Once("subscription:" + reference + "|" + planHandle,
                    find: t => FindSubscriptionAsync(customerId, planHandle, t),
                    write: async t =>
                    {
                        var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerReference = reference,
                                    // No card capture: invoice the customer rather than charge automatically.
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                }
                            }
                        }, NoRetry, t);
                        return ToDto(created.Subscription)
                            ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing provider returned no subscription.");
                    },
                    c);

                _logger.LogInformation("Subscription ready: plan {Plan}, state {State}", planHandle, sub.State);
                return sub;
            }, ct, linkCaller: false);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "subscribe");
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        try
        {
            return await Bounded<IReadOnlyList<SubscriptionDto>>(async c =>
            {
                var customer = await FindCustomerAsync(reference, c);
                if (customer?.Customer.Id is not int id) return Array.Empty<SubscriptionDto>();
                var subs = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: c);
                return subs.Select(s => ToDto(s.Subscription)).Where(s => s is not null).Select(s => s!).ToList();
            }, ct, linkCaller: true);
        }
        catch (Exception ex) when (ex is not SubscriptionException && ex is not OperationCanceledException)
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    // ---- Maxio calls -------------------------------------------------------------------------------

    private async Task<PlanListResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product))
            {
                if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto(p.Handle, p.Name ?? p.Handle, p.Description, p.PriceInCents ?? 0,
                    p.Interval, p.IntervalUnit?.Value));
            }
            if (items.Count < PerPage) { complete = true; break; }
        }
        if (!complete)
            _logger.LogWarning("Plan list stopped at the {MaxPages}-page cap; result is incomplete", MaxPages);
        return new PlanListResult(plans, complete);
    }

    private async Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return string.Equals(found.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase) ? found : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<CustomerResponse> CreateCustomerAsync(string reference, SubscriberIdentity who, CancellationToken ct)
    {
        var (first, last) = SplitName(who.Email);
        return await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = first,
                    LastName = last,
                    Email = who.Email,
                    Reference = reference,
                }
            }
        }, NoRetry, ct);
    }

    private async Task<SubscriptionDto?> FindSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subs = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return subs.Select(s => s.Subscription)
            .Where(s => s is not null
                        && s.Product?.Handle == planHandle
                        && !IsTerminal(s.State))
            .OrderByDescending(s => s!.CreatedAt)
            .Select(ToDto)
            .FirstOrDefault();
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private static bool IsTerminal(SubscriptionState? state) =>
        state is not null && (state == SubscriptionState.Canceled || state == SubscriptionState.Expired
                              || state == SubscriptionState.FailedToCreate);

    private static SubscriptionDto? ToDto(Subscription? s)
    {
        if (s is null) return null;
        return new SubscriptionDto(
            s.Id?.ToString(),
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.State?.Value ?? "unknown",
            s.NextAssessmentAt,
            s.CreatedAt);
    }

    private static string ReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    private static (string First, string Last) SplitName(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Cap(parts[0]) : "Customer";
        var last = parts.Length > 1 ? Cap(parts[^1]) : "Customer";
        return (first, last);

        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken caller, bool linkCaller)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        cts.CancelAfter(CallBudget);
        return await call(cts.Token);
    }

    private SubscriptionException Translate(Exception ex, string op)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> cs when cs.Error.TryGetErrorListResponse1(out var list):
                _logger.LogWarning("Maxio {Op} refused ({Status}): {Errors}", op, (int)cs.StatusCode, string.Join("; ", list.Errors));
                return new SubscriptionException(SubscriptionFailure.Rejected, "The billing provider rejected the subscription.", list.Errors.ToList(), ex);
            case ApiException<CreateCustomerError> cc when (int)cc.StatusCode == 422:
                _logger.LogWarning("Maxio {Op} refused customer ({Status})", op, (int)cc.StatusCode);
                return new SubscriptionException(SubscriptionFailure.Rejected, "The billing provider rejected the customer details.", null, ex);
            case ApiException api when (int)api.StatusCode == 429:
                _logger.LogWarning(ex, "Maxio {Op} rate limited", op);
                return new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is temporarily unavailable; retry shortly.", null, ex);
            case ApiException api:
                // 401/403 mean OUR credentials; anything else unmapped is an unknown: never the caller's fault.
                _logger.LogError(ex, "Maxio {Op} failed with status {Status}", op, (int)api.StatusCode);
                return new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider returned an unexpected response.", null, ex);
            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogWarning(ex, "Maxio {Op} timed out", op);
                return new SubscriptionException(SubscriptionFailure.Timeout, "The billing provider did not answer in time.", null, ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Maxio {Op} unreachable", op);
                return new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is unreachable.", null, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {Op}: credentials missing or rejected", op);
                return new SubscriptionException(SubscriptionFailure.Upstream, "Billing is misconfigured.", null, ex);
            default:
                _logger.LogError(ex, "Maxio {Op} failed unexpectedly", op);
                return new SubscriptionException(SubscriptionFailure.Upstream, "Billing failed unexpectedly.", null, ex);
        }
    }
}
