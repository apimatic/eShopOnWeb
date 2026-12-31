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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing behind the application's billing port. No SDK type or message leaves this class.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);

    // Neither create operation takes an idempotency key, so a write is sent once and never resent.
    private static readonly RequestOptions SendCustomerOnce = new() { MaxRetries = 0 };
    private static readonly RequestOptions SendSubscriptionOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(20) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, TimeProvider time,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        CallAsync("list plans", async () =>
        {
            var plans = new List<SubscriptionPlan>();
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PlansPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);

                plans.AddRange(products
                    .Select(item => item.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                    .Select(ToPlan));

                if (products.Count < PlansPerPage)
                {
                    return new SubscriptionPlanList(plans, IsTruncated: false);
                }
            }

            _logger.LogWarning("Stopped reading Maxio plans after {Pages} pages; the list is incomplete", MaxPlanPages);
            return new SubscriptionPlanList(plans, IsTruncated: true);
        });

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        CallAsync("find customer", async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
                return ToCustomer(response.Customer, reference);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference
                        }
                    }
                }, SendCustomerOnce, cancellationToken);

            if (response.Customer.Id is { } id)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for {CustomerReference}", id, customer.Reference);
                return new BillingCustomer(id, customer.Reference);
            }

            return await SettleAsync("create customer", customer.Reference, null,
                token => FindCustomerAsync(customer.Reference, token));
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio keeps customer references unique, so this may mean that the customer already exists.
            return await FindCustomerAsync(customer.Reference, cancellationToken)
                ?? throw Rejected("create customer", ex, DescribeRejection(ex));
        }
        catch (Exception ex) when (IsOutcomeUnknown(ex))
        {
            return await SettleAsync("create customer", customer.Reference, ex,
                token => FindCustomerAsync(customer.Reference, token));
        }
        catch (SdkException ex)
        {
            throw Translate("create customer", ex);
        }
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        CallAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", async () =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);

            // An unreadable entry is a failure: leaving it out could hide a live subscription.
            return response.Select(item => ToSubscription(item.Subscription) ?? throw UnusableAnswer("list subscriptions")).ToList();
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(int customerId, string reference, CancellationToken cancellationToken) =>
        CallAsync("find subscription", async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
                var subscription = ToSubscription(response.Subscription) ?? throw UnusableAnswer("find subscription");
                return response.Subscription?.Customer?.Id is { } owner && owner != customerId ? null : subscription;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = subscription.CustomerId,
                            ProductHandle = subscription.PlanHandle,
                            Reference = subscription.Reference,
                            // The shop captures no card, so Maxio invoices the shopper instead of charging one.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                }, SendSubscriptionOnce, cancellationToken);

            if (ToSubscription(response.Subscription) is { } created)
            {
                _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({SubscriptionReference}) for customer {CustomerId}",
                    created.Id, subscription.Reference, subscription.CustomerId);
                return created;
            }

            return await SettleAsync("create subscription", subscription.Reference, null,
                token => FindSentSubscriptionAsync(subscription, token));
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The reference is unique to this purchase, so anything stored under it is this purchase.
            return await FindSubscriptionAsync(subscription.CustomerId, subscription.Reference, cancellationToken)
                ?? throw Rejected("create subscription", ex, DescribeRejection(ex));
        }
        catch (Exception ex) when (IsOutcomeUnknown(ex))
        {
            return await SettleAsync("create subscription", subscription.Reference, ex,
                token => FindSentSubscriptionAsync(subscription, token));
        }
        catch (SdkException ex)
        {
            throw Translate("create subscription", ex);
        }
    }

    private async Task<CustomerSubscription?> FindSentSubscriptionAsync(NewSubscription sent, CancellationToken cancellationToken) =>
        await FindSubscriptionAsync(sent.CustomerId, sent.Reference, cancellationToken)
        ?? (await ListSubscriptionsAsync(sent.CustomerId, cancellationToken))
            .FirstOrDefault(subscription => subscription.Reference == sent.Reference);

    /// <summary>
    /// A write may have taken effect although no usable answer arrived. Reads it back, on a deadline of its
    /// own because the original one may be what expired, and reports the outcome as unknown if it is not there.
    /// </summary>
    private async Task<T> SettleAsync<T>(string operation, string reference, Exception? cause,
        Func<CancellationToken, Task<T?>> readBack) where T : class
    {
        _logger.LogWarning(cause, "Maxio gave no usable answer to {Operation} for {Reference}; reading it back", operation, reference);

        using var deadline = new CancellationTokenSource(SettlementBudget, _time);
        try
        {
            if (await readBack(deadline.Token) is { } found)
            {
                _logger.LogInformation("Maxio had completed {Operation} for {Reference}", operation, reference);
                return found;
            }
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read back {Operation} for {Reference}", operation, reference);
        }

        throw new BillingException(BillingFailure.OutcomeUnknown,
            "Your subscription request could not be confirmed yet. Please check your subscriptions in a few minutes.", cause);
    }

    /// <summary>Timeouts, dropped connections, server errors and unreadable successes. A 4xx is a definite refusal.</summary>
    private static bool IsOutcomeUnknown(Exception exception) => exception switch
    {
        ApiException ex => ex.StatusCode == HttpStatusCode.RequestTimeout || (int)ex.StatusCode is < 400 or >= 500,
        SdkConnectionException or OperationCanceledException => true,
        _ => false
    };

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex);
        }
    }

    private BillingException Translate(string operation, SdkException exception)
    {
        var status = (exception as ApiException)?.StatusCode;
        switch (status)
        {
            case HttpStatusCode.TooManyRequests:
                _logger.LogWarning(exception, "Maxio is throttling this site ({Operation})", operation);
                return new BillingException(BillingFailure.Busy, "The billing service is busy. Please try again shortly.", exception);

            // Our key, site or product family is wrong. None of that is the shopper's doing.
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound:
                _logger.LogError(exception, "Maxio answered {Status} to {Operation}; check the Maxio settings", (int)status, operation);
                return BillingException.Unavailable(exception);

            default:
                _logger.LogError(exception, "Maxio call failed: {Operation} ({Status})", operation, (int?)status);
                return BillingException.Unavailable(exception);
        }
    }

    private BillingException Rejected(string operation, ApiException exception, IReadOnlyList<string> reasons)
    {
        _logger.LogWarning(exception, "Maxio refused to {Operation}", operation);
        var detail = reasons.Count == 0 ? "" : " " + string.Join(" ", reasons);
        return new BillingException(BillingFailure.Rejected, "The billing service refused the subscription." + detail, exception);
    }

    private static IReadOnlyList<string> DescribeRejection(ApiException exception)
    {
        switch (exception)
        {
            case ApiException<CreateSubscriptionError> ex when ex.Error.TryGetErrorListResponseModel(out var body):
                return body.Errors;
            case ApiException<CreateCustomerError> ex when ex.Error.TryGetCustomerErrorResponseModel(out var body) && body.Errors is not null:
                if (body.Errors.TryGetListOfString(out var messages))
                {
                    return messages;
                }

                return body.Errors.TryGetCustomerError(out var error) && error.Customer is not null
                    ? new[] { error.Customer }
                    : Array.Empty<string>();
            default:
                return Array.Empty<string>();
        }
    }

    private BillingException UnusableAnswer(string operation)
    {
        _logger.LogError("Maxio's answer to {Operation} lacks required data", operation);
        return BillingException.Unavailable();
    }

    private BillingCustomer ToCustomer(Customer customer, string reference) =>
        customer.Id is { } id ? new BillingCustomer(id, reference) : throw UnusableAnswer("find customer");

    private SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        ToAmount(product.PriceInCents),
        product.Interval,
        product.IntervalUnit?.Value,
        _settings.ProductFamilyHandle!);

    private static CustomerSubscription? ToSubscription(Subscription? subscription) =>
        subscription?.Id is not { } id
            ? null
            : new CustomerSubscription(
                id,
                subscription.Reference,
                subscription.State?.Value ?? "unknown",
                !HasEnded(subscription.State),
                subscription.Product?.Handle,
                subscription.Product?.Name,
                subscription.Product?.ProductFamily?.Handle,
                ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
                subscription.Currency,
                subscription.Product?.Interval,
                subscription.Product?.IntervalUnit?.Value,
                subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
                subscription.CancelAtEndOfPeriod ?? false);

    private static bool HasEnded(SubscriptionState? state) =>
        state is not null
        && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private static decimal? ToAmount(long? cents) => cents / 100m;
}
