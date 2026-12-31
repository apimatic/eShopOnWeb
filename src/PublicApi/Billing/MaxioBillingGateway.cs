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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Talks to Maxio Advanced Billing. Every SDK failure leaves this class as a
/// <see cref="BillingException"/> whose message is safe to show to an API caller.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;

    // Writes are sent once. A repeat could create a second record.
    private static readonly RequestOptions SingleAttempt = new()
    {
        MaxRetries = 0,
        Timeout = TimeSpan.FromSeconds(20)
    };

    // Ceiling on one read, retries and backoff included.
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _productFamilyHandle;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _productFamilyHandle = settings.Value.ProductFamilyHandle!;
        _logger = logger;
    }

    public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync("list subscription plans", async token =>
        {
            var plans = new List<SubscriptionPlan>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_productFamilyHandle}",
                        Page = page,
                        PerPage = PlansPerPage
                    },
                    cancellationToken: token);

                plans.AddRange(products
                    .Select(response => response.Product)
                    .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                    .Select(ToPlan));

                if (products.Count < PlansPerPage)
                {
                    break;
                }

                if (page == MaxPlanPages)
                {
                    truncated = true;
                    _logger.LogWarning("Plan list truncated after {Pages} pages.", MaxPlanPages);
                    break;
                }
            }

            return new PlanCatalog(plans.OrderBy(plan => plan.PriceInCents).ToList(), truncated);
        }, cancellationToken);

    public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<int?>("look up the billing customer", async token =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: token);

                return response.Customer.Id
                    ?? throw Unreadable("look up the billing customer");
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    public Task<int> CreateCustomerAsync(NewBillingCustomer customer) =>
        WriteAsync("create the billing customer", async () =>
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
                },
                SingleAttempt);

            return response.Customer.Id ?? throw UnknownOutcome("create the billing customer");
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CustomerSubscription>>("list subscriptions", async token =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: token);

            // A row that cannot be identified must not be dropped: it could be the subscription that
            // stops a duplicate.
            return responses
                .Select(response => ToSubscription(response.Subscription) ?? throw Unreadable("list subscriptions"))
                .ToList();
        }, cancellationToken);

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference) =>
        WriteAsync("create the subscription", async () =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = planHandle,
                            Reference = reference,
                            // No card is captured, so the shopper is invoiced instead of charged.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                },
                SingleAttempt);

            return ToSubscription(response.Subscription) ?? throw UnknownOutcome("create the subscription");
        });

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync("look up the subscription", async token =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token);

                return ToSubscription(response.Subscription);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken);

    private async Task<T> ReadAsync<T>(string action, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is 401 or 403)
            {
                throw CredentialsRefused(action, ex);
            }

            _logger.LogWarning("Maxio could not {Action}: HTTP {Status} ({Error}).", action, status, ex.GetType().Name);
            throw status is 408 or 429
                ? Busy(ex)
                : Unavailable(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio timed out trying to {Action}.", action);
            throw Busy(ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio was unreachable trying to {Action}.", action);
            throw Unavailable(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw CredentialsRefused(action, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio did not {Action} within {Budget}.", action, ReadBudget);
            throw Busy(ex);
        }
    }

    private async Task<T> WriteAsync<T>(string action, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;

            // Only a client error says for certain that nothing was created.
            var refused = status is >= 400 and < 500 and not (408 or 425 or 429);
            if (!refused)
            {
                _logger.LogError("Maxio outcome unknown trying to {Action}: HTTP {Status} ({Error}).",
                    action, status, ex.GetType().Name);
                throw UnknownOutcome(action, ex);
            }

            if (status is 401 or 403)
            {
                throw CredentialsRefused(action, ex);
            }

            var reasons = ProviderReasons(ex);
            _logger.LogWarning("Maxio refused to {Action}: HTTP {Status} {Reasons}", action, status, reasons);
            throw new BillingException(BillingFailure.Rejected,
                reasons.Length == 0
                    ? $"The billing provider refused to {action}."
                    : $"The billing provider refused to {action}: {reasons}",
                ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio outcome unknown trying to {Action}: no response.", action);
            throw UnknownOutcome(action, ex);
        }
        catch (AuthSchemeException ex)
        {
            // Raised before anything is sent.
            throw CredentialsRefused(action, ex);
        }
    }

    private static string ProviderReasons(ApiException exception)
    {
        IEnumerable<string> reasons = Array.Empty<string>();
        if (exception is ApiException<CreateSubscriptionError> subscription
            && subscription.Error.TryGetErrorListResponseModel(out var list))
        {
            reasons = list.Errors;
        }
        else if (exception is ApiException<CreateCustomerError> customer
            && customer.Error.TryGetCustomerErrorResponseModel(out var model)
            && model.Errors is { } errors)
        {
            if (errors.TryGetListOfString(out var messages))
            {
                reasons = messages;
            }
            else if (errors.TryGetCustomerError(out var error) && error.Customer is { } message)
            {
                reasons = new[] { message };
            }
            else if (errors.TryGetUnknown(out var raw))
            {
                reasons = new[] { raw.ToString() };
            }
        }

        return string.Join("; ", reasons);
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents ?? 0,
        product.Interval,
        product.IntervalUnit?.Value);

    private static CustomerSubscription? ToSubscription(Subscription? subscription)
    {
        if (subscription?.Id is not { } id)
        {
            return null;
        }

        var state = subscription.State?.Value;
        return new CustomerSubscription(
            id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            state,
            CustomerSubscription.HasEnded(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);
    }

    private BillingException CredentialsRefused(string action, Exception inner)
    {
        _logger.LogError("Maxio rejected our credentials while trying to {Action} ({Error}). Check Maxio:ApiKey and Maxio:Subdomain.",
            action, inner.GetType().Name);
        return Unavailable(inner);
    }

    private BillingException Unreadable(string action)
    {
        _logger.LogError("Maxio returned an incomplete response trying to {Action}.", action);
        return Unavailable(null);
    }

    private static BillingException Unavailable(Exception? inner) =>
        new(BillingFailure.Unavailable, "Subscription billing is currently unavailable.", inner);

    private static BillingException Busy(Exception inner) =>
        new(BillingFailure.Busy, "The billing provider is busy. Try again shortly.", inner);

    private static BillingException UnknownOutcome(string action, Exception? inner = null) =>
        new(BillingFailure.OutcomeUnknown,
            "Your request was sent but could not be confirmed. Check your subscriptions shortly before trying again.",
            inner);
}
