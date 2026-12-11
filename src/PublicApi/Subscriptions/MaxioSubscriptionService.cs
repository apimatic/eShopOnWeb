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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The one place that talks to Maxio Advanced Billing. Maxio is the system of record: nothing is stored
/// locally, repeats are settled against Maxio's own records (customer reference / subscription reference).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    private TimeSpan Budget => TimeSpan.FromSeconds(_settings.CallBudgetSeconds);

    // ---- public operations -------------------------------------------------------------------

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Budget);
            return await FetchPlansAsync(cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "listing plans");
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userId, string planHandle, CancellationToken ct)
    {
        try
        {
            // Invariant: only plans this app offers (the configured family's plans) may be subscribed to.
            PlanList offered;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(Budget);
                offered = await FetchPlansAsync(readCts.Token);
            }
            if (!offered.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            {
                if (offered.Truncated)
                {
                    throw new SubscriptionException(HttpStatusCode.ServiceUnavailable,
                        "The plan list could not be fully read; please try again.");
                }
                throw new SubscriptionException(HttpStatusCode.BadRequest,
                    $"Unknown plan '{planHandle}'. Use GET /api/subscription-plans for the available plans.");
            }

            // Writes run on the call budget alone: a caller hanging up must not cut a write Maxio may be carrying out.
            using var writeCts = new CancellationTokenSource(Budget);
            var wct = writeCts.Token;

            var customer = await _converge.Once($"customer:{userId}",
                c => FindCustomerAsync(userId, c),
                c => CreateCustomerAsync(userId, c),
                wct);
            if (customer.Id is not { } customerId)
            {
                throw new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider returned an unusable customer.");
            }

            var key = SubscriptionKey(userId, planHandle);
            var sub = await _converge.Once($"subscription:{key}",
                c => FindSubscriptionAsync(customerId, key, c),
                c => CreateSubscriptionAsync(customerId, planHandle, key, c),
                wct);

            _logger.LogInformation("Subscription {SubscriptionId} for user {UserId} on plan {Plan} is {State}",
                sub.Id, userId, planHandle, sub.State?.Value);
            return ToDto(sub);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "subscribing");
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Budget);
            var customer = await FindCustomerAsync(userId, cts.Token);
            if (customer?.Id is not { } customerId) return Array.Empty<SubscriptionDto>();

            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cts.Token);
            return responses
                .Select(r => r.Subscription)
                .Where(s => s is not null)
                .Select(s => ToDto(s!))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not SubscriptionException)
        {
            throw Translate(ex, "listing subscriptions");
        }
    }

    // ---- Maxio calls -------------------------------------------------------------------------

    private async Task<PlanList> FetchPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Price = FormatPrice(p.PriceInCents, p.Interval, p.IntervalUnit?.Value),
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (batch.Count < PageSize) break;
        }
        return new PlanList(plans, truncated);
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = response.Customer;
            return c is not null && string.Equals(c.Reference, userId, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Maxio holds no customer with this reference
        }
    }

    private async Task<Customer> CreateCustomerAsync(string userId, CancellationToken ct)
    {
        var local = userId.Split('@')[0];
        var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Shopper",
                    Email = userId,
                    Reference = userId,
                },
            },
        }, cancellationToken: ct);
        return response.Customer;
    }

    private async Task<Subscription?> FindSubscriptionAsync(int customerId, string key, CancellationToken ct)
    {
        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return responses
            .Select(r => r.Subscription)
            .FirstOrDefault(s => s is not null && string.Equals(s.Reference, key, StringComparison.Ordinal));
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string key, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    Reference = key,
                    PaymentCollectionMethod = ResolveCollectionMethod(),
                },
            },
        }, cancellationToken: ct);
        return response.Subscription ?? throw new SubscriptionException(HttpStatusCode.BadGateway,
            "Billing provider returned no subscription.");
    }

    // ---- helpers -----------------------------------------------------------------------------

    private CollectionMethod? ResolveCollectionMethod() =>
        !string.IsNullOrWhiteSpace(_settings.PaymentCollectionMethod)
        && CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var m) ? m : null;

    private static string SubscriptionKey(string userId, string planHandle) => $"{userId}:{planHandle}";

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Price = FormatPrice(s.ProductPriceInCents, s.Product?.Interval, s.Product?.IntervalUnit?.Value),
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
    };

    private static string FormatPrice(long? cents, int? interval, string? unit)
    {
        if (cents is null) return "";
        var amount = (cents.Value / 100m).ToString("C2", CultureInfo.GetCultureInfo("en-US"));
        if (interval is null || unit is null) return amount;
        return interval == 1 ? $"{amount}/{unit}" : $"{amount}/{interval} {unit}s";
    }

    /// <summary>One mapping from SDK failure kind to a caller-safe error; never leaks SDK types or secrets.</summary>
    private SubscriptionException Translate(Exception ex, string action)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning(ex, "Maxio rejected request while {Action}: HTTP {Status}", action, status);
                // Our credentials / our quota are not the caller's fault.
                if (status is 401 or 403) return new(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex);
                if (status == 429) return new(HttpStatusCode.ServiceUnavailable, "Billing provider temporarily unavailable.", ex);
                if (status == 422) return new((HttpStatusCode)422, DescribeValidation(ex), ex);
                return new(HttpStatusCode.BadGateway, "Billing provider could not process the request.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out while {Action}", action);
                return new(HttpStatusCode.GatewayTimeout, "Billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable while {Action}", action);
                return new(HttpStatusCode.BadGateway, "Billing provider unreachable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure while {Action}", action);
                return new(HttpStatusCode.BadGateway, "Billing provider call failed.", ex);
        }
    }

    private static string DescribeValidation(Exception ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> s
                    when s.Error.TryGetErrorListResponse1(out var list) && list.Errors is { Count: > 0 }:
                    return string.Join("; ", list.Errors);
                case ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> c
                    when c.Error.TryGetCustomerErrorResponse1(out var cust):
                    return "The customer could not be created: " + System.Text.Json.JsonSerializer.Serialize(cust.Errors);
            }
        }
        catch
        {
            // fall through to the generic message
        }
        return "The billing provider rejected the request.";
    }
}
