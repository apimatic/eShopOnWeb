using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Maxio-backed subscription billing. Maxio is the only store: the customer is keyed by the normalized
/// user name (as the customer reference) and the subscription by "eshop:{user}:{plan}" (its reference).
/// </summary>
public class MaxioSubscriptionBilling : ISubscriptionBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 20;
    private const string PlaceholderLastName = "Customer";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionBilling> _logger;

    public MaxioSubscriptionBilling(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options,
        Converge converge, ILogger<MaxioSubscriptionBilling> logger)
    {
        _client = client;
        _options = options.Value;
        _converge = converge;
        _logger = logger;
    }

    /// <summary>Stable per-user key: the normalized (upper-case) user name from the token.</summary>
    public static string UserKey(string userName) => userName.Trim().ToUpperInvariant();

    public static string SubscriptionReference(string userKey, string planHandle) => $"eshop:{userKey}:{planHandle}";

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Bounded(ct, token => ReadPlansAsync(token), "list plans");

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken ct) =>
        Bounded(ct, async token =>
        {
            var key = UserKey(userName);
            var customer = await FindCustomerAsync(key, token);
            if (customer?.Id is not int customerId) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();

            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token);

            return (IReadOnlyList<SubscriptionDto>)responses
                .Select(r => r.Subscription)
                .Where(s => s is not null
                            && string.Equals(s.Product?.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.Ordinal))
                .Select(s => ToDto(s!))
                .ToList();
        }, "list subscriptions");

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string email, string planHandle, CancellationToken ct)
    {
        // Writes run on the call budget alone: a caller hanging up must not cut a write Maxio may be carrying out.
        return await Bounded(CancellationToken.None, async token =>
        {
            // Invariant: the plan must be one the configured family offers.
            var plans = await ReadPlansAsync(token);
            if (!plans.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            {
                if (plans.Truncated)
                    throw new MaxioBillingException(503, "The plan catalog could not be fully read; try again later.");
                throw new MaxioBillingException(400, "Unknown subscription plan.");
            }

            var key = UserKey(userName);
            var customer = await _converge.Once($"customer:{key}",
                t => FindCustomerAsync(key, t),
                t => CreateCustomerAsync(key, email, t),
                token);
            if (customer.Id is not int customerId)
                throw new MaxioBillingException(502, "Billing returned an unreadable customer.");

            var reference = SubscriptionReference(key, planHandle);
            var subscription = await _converge.Once($"sub:{key}:{planHandle}",
                t => FindSubscriptionAsync(reference, t),
                t => CreateSubscriptionAsync(customerId, planHandle, reference, t),
                token);

            var dto = ToDto(subscription);
            _logger.LogInformation("Subscription ready: plan {Plan}, customer {CustomerId}, subscription {SubscriptionId}, state {State}",
                planHandle, customerId, dto.Id, dto.State);
            return dto;
        }, "subscribe");
    }

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var result = new PlanList();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null))
            {
                result.Plans.Add(new PlanDto
                {
                    Handle = p!.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = p.PriceInCents is long c ? c / 100m : null,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PerPage) return result;
        }
        result.Truncated = true;
        return result;
    }

    private async Task<Customer?> FindCustomerAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: ct);
            var customer = response.Customer;
            return string.Equals(customer.Reference, key, StringComparison.Ordinal) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string key, string email, CancellationToken ct)
    {
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                    LastName = PlaceholderLastName,
                    Email = email,
                    Reference = key,
                },
            },
        }, cancellationToken: ct);
        return response.Customer;
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            var s = response.Subscription;
            return s is not null && string.Equals(s.Reference, reference, StringComparison.Ordinal) ? s : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken ct)
    {
        SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        // Plans do not require a payment method: collect by invoice (no card capture / 3-DS).
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                    },
                },
            }, cancellationToken: ct);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            if (ex.Error.TryGetErrorListResponse1(out var errors))
                _logger.LogWarning("Maxio rejected CreateSubscription ({Status}): {Errors}", (int)ex.StatusCode, string.Join("; ", errors.Errors));
            throw;
        }
        return response.Subscription ?? throw new MaxioBillingException(502, "Billing returned an unreadable subscription.");
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var price = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionDto
        {
            Id = s.Id,
            Reference = s.Reference,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = price,
            Price = price is long c ? c / 100m : null,
            Interval = s.Product?.Interval,
            IntervalUnit = s.Product?.IntervalUnit?.Value,
            NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        };
    }

    /// <summary>One whole-call budget and one translation ladder for every Maxio operation.</summary>
    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call, string what)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (MaxioBillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && cts.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded the {Budget}s budget", what, CallBudget.TotalSeconds);
            throw new MaxioBillingException(504, "Billing did not answer in time.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applied", what);
            throw new MaxioBillingException(502, "Billing is unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: timed out", what);
            throw new MaxioBillingException(504, "Billing did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreachable", what);
            throw new MaxioBillingException(502, "Billing is unreachable.", ex);
        }
        catch (ApiException ex)
        {
            // Covers ApiException<TError> (typed or raw) and ResponseDeserializationException alike.
            var code = (int)ex.StatusCode;
            _logger.LogWarning("Maxio {Operation} returned HTTP {Status} ({Kind})", what, code, ex.GetType().Name);
            if (ex is not ResponseDeserializationException && code == 422)
                throw new MaxioBillingException(422, "Billing rejected the request.", ex);
            if (code == 429)
                throw new MaxioBillingException(503, "Billing is temporarily unavailable.", ex);
            throw new MaxioBillingException(502, "Billing returned an error.", ex);
        }
    }
}
