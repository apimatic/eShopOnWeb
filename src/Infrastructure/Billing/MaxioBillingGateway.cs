using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>The only place that talks to Maxio. No SDK type or exception leaves it.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const int SettleAttempts = 3;
    private const string SiteCacheKey = "maxio-site";

    // One attempt each: the SDK would resend even a POST on some statuses, and Maxio has no idempotency key.
    private static readonly RequestOptions CustomerWrite = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(10) };
    private static readonly RequestOptions SubscriptionWrite = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };
    private static readonly RequestOptions SettleRead = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(3) };
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SettleInterval = TimeSpan.FromSeconds(1);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        TimeProvider clock,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _clock = clock;
        _logger = logger;
    }

    public async Task<BillingPlanList> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<Product>();
        var isComplete = false;

        for (var page = 1; page <= MaxPlanPages && !isComplete; page++)
        {
            var responses = await ReadAsync("list plans", () => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                    IncludeArchived = false
                }, cancellationToken: cancellationToken));

            products.AddRange(responses.Select(r => r.Product));
            isComplete = responses.Count < PlansPerPage;
        }

        if (!isComplete)
        {
            _logger.LogWarning("Stopped reading the Maxio plan list after {PageCount} pages", MaxPlanPages);
        }

        var currency = (await GetSiteAsync(cancellationToken))?.Currency;
        var plans = new List<BillingPlan>();
        foreach (var product in products.Where(p => p.ArchivedAt is null))
        {
            if (string.IsNullOrWhiteSpace(product.Handle))
            {
                _logger.LogWarning("Maxio product {ProductId} has no handle and cannot be offered as a plan", product.Id);
                continue;
            }

            plans.Add(new BillingPlan(product.Handle, product.Name ?? product.Handle, product.Description,
                ToAmount(product.PriceInCents), currency, product.Interval, product.IntervalUnit?.Value,
                product.RequireCreditCard ?? false));
        }

        return new BillingPlanList(plans, isComplete);
    }

    public async Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var customer = await ReadAsync("find customer", () => FindCustomerAsync(customerReference, null, cancellationToken));
        return customer?.Id;
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var responses = await ReadAsync("list subscriptions", () => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken));

        return responses
            .Select(r => r.Subscription)
            .OfType<Subscription>()
            .Where(IsForOurPlans)
            .Select(ToBillingSubscription)
            .ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default)
    {
        var subscription = await ReadAsync("find subscription",
            () => FindSubscriptionAsync(subscriptionReference, null, cancellationToken));
        return subscription is null ? null : ToBillingSubscription(subscription);
    }

    public async Task<int> CreateCustomerAsync(NewBillingCustomer customer)
    {
        const string operation = "create customer";
        Exception? cause = null;
        try
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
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
            }, CustomerWrite);

            if (response.Customer.Id is { } id)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} ({Reference})", id, customer.Reference);
                return id;
            }
        }
        catch (SdkException ex) when (IsDefiniteRefusal(ex))
        {
            // Maxio also refuses a reference it already knows, in which case the customer is there.
            if (IsValidationFailure(ex) && (await SettleCustomerAsync(customer.Reference, attempts: 1))?.Id is { } existing)
            {
                return existing;
            }

            throw Translate(ex, operation, ex is ApiException<CreateCustomerError> typed ? DetailsOf(typed.Error) : null);
        }
        catch (SdkException ex)
        {
            cause = ex;
        }

        return (await SettleCustomerAsync(customer.Reference, SettleAttempts))?.Id
            ?? throw OutcomeUnknown(cause, operation, customer.Reference);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference)
    {
        const string operation = "create subscription";
        var site = await GetSiteAsync(CancellationToken.None);
        Exception? cause = null;
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        CustomerId = customerId,
                        ProductHandle = planHandle,
                        Reference = subscriptionReference,
                        // No card is captured, so there is nothing to collect from automatically: Maxio sends invoices.
                        // Sites on the older statements architecture call that "invoice".
                        PaymentCollectionMethod = site?.RelationshipInvoicingEnabled == false
                            ? CollectionMethod.Invoice
                            : CollectionMethod.Remittance
                    }
                }
            }, SubscriptionWrite);

            if (response.Subscription is { Id: not null } created)
            {
                return ToBillingSubscription(created);
            }
        }
        catch (SdkException ex) when (IsDefiniteRefusal(ex))
        {
            if (IsValidationFailure(ex) && await SettleSubscriptionAsync(subscriptionReference, attempts: 1) is { } existing
                && IsLive(existing.State))
            {
                return ToBillingSubscription(existing);
            }

            throw Translate(ex, operation, ex is ApiException<CreateSubscriptionError> typed ? DetailsOf(typed.Error) : null);
        }
        catch (SdkException ex)
        {
            cause = ex;
        }

        return await SettleSubscriptionAsync(subscriptionReference, SettleAttempts) is { } settled
            ? ToBillingSubscription(settled)
            : throw OutcomeUnknown(cause, operation, subscriptionReference);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, RequestOptions? options, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, options, cancellationToken);
            return response.Customer.Id is not null
                ? response.Customer
                : throw new BillingException(BillingFailure.Unavailable, UnreadableMessage);
        }
        // Only a plain 404 means "no such customer". An unreadable answer must not lead to creating a second one.
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, RequestOptions? options, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, options, cancellationToken);
            return response.Subscription is { Id: not null } subscription && subscription.Reference == reference
                ? subscription
                : throw new BillingException(BillingFailure.Unavailable, UnreadableMessage);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer?> SettleCustomerAsync(string reference, int attempts) =>
        SettleAsync(token => FindCustomerAsync(reference, SettleRead, token), reference, attempts);

    private Task<Subscription?> SettleSubscriptionAsync(string reference, int attempts) =>
        SettleAsync(token => FindSubscriptionAsync(reference, SettleRead, token), reference, attempts);

    /// <summary>Finds out whether a write whose answer was lost has landed after all. Null means "not that we can see".</summary>
    private async Task<T?> SettleAsync<T>(Func<CancellationToken, Task<T?>> find, string reference, int attempts) where T : class
    {
        using var budget = new CancellationTokenSource(SettleBudget);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (attempt > 1)
                {
                    await Task.Delay(SettleInterval, _clock, budget.Token);
                }

                if (await find(budget.Token) is { } found)
                {
                    _logger.LogWarning("Confirmed {Reference} in Maxio by looking it up after the write", reference);
                    return found;
                }
            }
            catch (Exception ex) when (ex is SdkException or BillingException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "Looking up {Reference} in Maxio failed on attempt {Attempt}", reference, attempt);
            }
        }

        return null;
    }

    /// <summary>
    /// Site-wide settings, or null when unavailable: nothing here is worth failing a request for. Cached because they
    /// practically never change.
    /// </summary>
    private async Task<Site?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out Site? cached))
        {
            return cached;
        }

        try
        {
            var site = (await _client.Sites.ReadSite(SettleRead, cancellationToken)).Site;
            return _cache.Set(SiteCacheKey, site, TimeSpan.FromHours(1));
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Maxio site settings are unavailable; continuing without them");
            return null;
        }
    }

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, operation, null);
        }
    }

    // A status below 500 other than 408 says Maxio did not act on the request; so does never having sent it.
    // Anything else on a write (5xx, timeout, broken connection, unreadable success) leaves the outcome open.
    private static bool IsDefiniteRefusal(SdkException exception) => exception switch
    {
        ApiException { StatusCode: HttpStatusCode.RequestTimeout } => false,
        ApiException api => (int)api.StatusCode is >= 300 and < 500,
        AuthSchemeException => true,
        _ => false
    };

    private static bool IsValidationFailure(SdkException exception) =>
        exception is ApiException { StatusCode: HttpStatusCode.UnprocessableEntity };

    private const string UnreadableMessage = "The billing system returned a response that could not be processed.";

    private BillingException Translate(SdkException exception, string operation, IReadOnlyList<string>? details)
    {
        var status = (exception as ApiException)?.StatusCode;
        var failure = exception switch
        {
            SdkTimeoutException => BillingFailure.Timeout,
            ApiException { StatusCode: HttpStatusCode.TooManyRequests } => BillingFailure.RateLimited,
            ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => BillingFailure.Rejected,
            // Credentials, addresses, outages and unreadable answers: nothing the shopper did or can fix.
            _ => BillingFailure.Unavailable
        };

        _logger.Log(failure is BillingFailure.Unavailable or BillingFailure.Timeout ? LogLevel.Error : LogLevel.Warning,
            exception, "Maxio call '{Operation}' failed with status {Status}", operation, (int?)status);

        return new BillingException(failure, failure switch
        {
            BillingFailure.Timeout => "The billing system did not answer in time.",
            BillingFailure.RateLimited => "The billing system is busy. Try again in a moment.",
            BillingFailure.Rejected => "The billing system rejected the request.",
            _ => "The billing system is currently unavailable."
        }, exception, details);
    }

    private BillingException OutcomeUnknown(Exception? cause, string operation, string reference)
    {
        _logger.LogError(cause, "The outcome of Maxio call '{Operation}' for {Reference} is unknown", operation, reference);
        return new BillingException(BillingFailure.OutcomeUnknown,
            "The billing system has not confirmed the request yet. Check your subscriptions in a moment before trying again.",
            cause);
    }

    private static IReadOnlyList<string>? DetailsOf(CreateSubscriptionError error) =>
        error.TryGetErrorListResponseModel(out var body) ? body.Errors : null;

    private static IReadOnlyList<string>? DetailsOf(CreateCustomerError error) =>
        error.TryGetCustomerErrorResponseModel(out var body)
            ? body.Errors?.Match(
                onCustomerError: e => e.Customer is null ? null : new[] { e.Customer },
                onListOfString: messages => messages,
                otherwise: _ => (IReadOnlyList<string>?)null)
            : null;

    // The site may sell other things to the same customer. A reply that omits the family is taken as ours.
    private bool IsForOurPlans(Subscription subscription) =>
        subscription.Product is { } product
        && (product.ProductFamily?.Handle is not { } family || family == _settings.ProductFamilyHandle);

    private BillingSubscription ToBillingSubscription(Subscription subscription)
    {
        var isLive = IsLive(subscription.State);
        var cancelsAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;
        return new BillingSubscription(
            subscription.Id ?? throw new BillingException(BillingFailure.Unavailable, UnreadableMessage),
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.State?.Value,
            isLive,
            ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            subscription.Currency ?? (_cache.TryGetValue(SiteCacheKey, out Site? site) ? site?.Currency : null),
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            isLive && !cancelsAtEndOfPeriod ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            cancelsAtEndOfPeriod,
            subscription.CreatedAt,
            subscription.CanceledAt);
    }

    // Only Maxio's end-of-life states free the shopper to subscribe again. A state this code does not know counts as
    // live, since refusing a second subscription is easier to put right than billing twice.
    private static bool IsLive(SubscriptionState? state) =>
        state != SubscriptionState.Canceled
        && state != SubscriptionState.Expired
        && state != SubscriptionState.FailedToCreate
        && state != SubscriptionState.TrialEnded;

    private static decimal? ToAmount(long? cents) => cents / 100m;
}
