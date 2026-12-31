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

/// <summary>The only place that talks to Maxio. SDK types and SDK exceptions do not leave it.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PLANS_PER_PAGE = 200; // the most Maxio returns per page
    private const int MAX_PLAN_PAGES = 25;
    private const string SITE_CACHE_KEY = "maxio-site";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromHours(1);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>One attempt only: a create that is sent twice bills twice.</summary>
    private static RequestOptions WriteOptions => new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(15) };

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        var (products, isTruncated) = await GetProductsAsync(cancellationToken);
        var currency = (await GetSiteAsync(cancellationToken))?.Currency;

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products.Where(p => p.ArchivedAt == null))
        {
            if (string.IsNullOrWhiteSpace(product.Handle) || product.PriceInCents == null)
            {
                _logger.LogWarning("Maxio product {ProductId} has no handle or price and is not offered as a plan", product.Id);
                continue;
            }

            plans.Add(new SubscriptionPlan
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                Description = product.Description,
                PriceInCents = product.PriceInCents.Value,
                Currency = currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit?.Value,
                TrialInterval = product.TrialInterval,
                TrialIntervalUnit = product.TrialIntervalUnit?.Value,
                TrialPriceInCents = product.TrialPriceInCents,
                SetupFeeInCents = product.InitialChargeInCents,
                RequiresPaymentMethod = product.RequireCreditCard ?? false
            });
        }

        return new SubscriptionPlanCatalog(plans, isTruncated);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken)
    {
        const string operation = "ReadCustomerByReference";
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference }, cancellationToken: cancellationToken);
            return ToCustomer(response) ?? throw Unusable(operation);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw TranslateRead(operation, ex);
        }
    }

    public async Task<IReadOnlyList<PlanSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
            return responses.Select(ToSubscription).OfType<PlanSubscription>().ToList();
        }
        catch (SdkException ex)
        {
            throw TranslateRead("ListCustomerSubscriptions", ex);
        }
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        const string operation = "FindSubscription";
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference }, cancellationToken: cancellationToken);
            return ToSubscription(response) ?? throw Unusable(operation);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw TranslateRead(operation, ex);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber)
    {
        const string operation = "CreateCustomer";
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = subscriber.FirstName,
                    LastName = subscriber.LastName,
                    Email = subscriber.Email,
                    Reference = subscriber.Reference
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, WriteOptions, CancellationToken.None);
            return ToCustomer(response) ?? throw UnknownOutcome(operation);
        }
        catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
        {
            throw Rejected(operation, ex, GetMessages(body));
        }
        catch (SdkException ex)
        {
            throw TranslateWrite(operation, ex);
        }
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string subscriptionReference)
    {
        const string operation = "CreateSubscription";
        var collectionMethod = await GetCollectionMethodAsync(plan);
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    Reference = subscriptionReference,
                    PaymentCollectionMethod = collectionMethod
                }
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, WriteOptions, CancellationToken.None);
            return ToSubscription(response) ?? throw UnknownOutcome(operation);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
        {
            throw Rejected(operation, ex, body.Errors);
        }
        catch (SdkException ex)
        {
            throw TranslateWrite(operation, ex);
        }
    }

    private async Task<(List<Product> Products, bool IsTruncated)> GetProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var seen = new HashSet<int?>();

        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            IReadOnlyList<ProductResponse> responses;
            try
            {
                responses = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PLANS_PER_PAGE,
                    IncludeArchived = false
                }, cancellationToken: cancellationToken);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError(ex, "Maxio has no product family with the handle configured in {Key}",
                    $"{MaxioSettings.CONFIG_NAME}:{nameof(MaxioSettings.ProductFamilyHandle)}");
                throw new BillingException(BillingFailure.ProviderError, "Subscription plans are not available.", ex);
            }
            catch (SdkException ex)
            {
                throw TranslateRead("ListProductsForProductFamily", ex);
            }

            var added = responses.Select(r => r.Product).Where(p => seen.Add(p.Id)).ToList();
            products.AddRange(added);
            if (responses.Count < PLANS_PER_PAGE)
            {
                return (products, IsTruncated: false);
            }

            if (added.Count == 0)
            {
                break; // a full page of products already seen: paging is not advancing
            }
        }

        _logger.LogWarning("The Maxio product family could not be read in full; {Count} products were read", products.Count);
        return (products, IsTruncated: true);
    }

    /// <summary>
    /// eShopOnWeb captures no payment method, and Maxio refuses to charge one automatically when none is on file. Plans
    /// that do not require one are therefore billed by invoice. The others are left to Maxio, which says what is missing.
    /// </summary>
    private async Task<CollectionMethod?> GetCollectionMethodAsync(SubscriptionPlan plan)
    {
        if (plan.RequiresPaymentMethod)
        {
            return null;
        }

        // The same thing has another name on sites that still use Maxio's older statement-based billing.
        var site = await GetSiteAsync(CancellationToken.None);
        return site?.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
    }

    /// <summary>
    /// The site holds the currency, which a Maxio product does not carry. Null when it cannot be read: plans are still
    /// useful without a currency.
    /// </summary>
    private async Task<Site?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SITE_CACHE_KEY, out Site? site))
        {
            return site;
        }

        try
        {
            var response = await _client.Sites.ReadSite(
                new RequestOptions { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(5) }, cancellationToken);
            return _cache.Set(SITE_CACHE_KEY, response.Site, _siteCacheDuration);
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "The Maxio site could not be read; plans are returned without a currency");
            return null;
        }
    }

    private static BillingCustomer? ToCustomer(CustomerResponse response)
        => response.Customer.Id is { } id ? new BillingCustomer(id) : null;

    private static PlanSubscription? ToSubscription(SubscriptionResponse response)
    {
        if (response.Subscription is not { Id: { } id } subscription)
        {
            return null;
        }

        var hasEnded = HasEnded(subscription.State);
        return new PlanSubscription
        {
            Id = id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            State = subscription.State?.Value ?? "unknown",
            HasEnded = hasEnded,
            NextBillingDate = hasEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CancelsAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }

    /// <summary>
    /// On-hold, suspended and undeclared states count as live: they can resume, and a second subscription would then bill
    /// the shopper twice.
    /// </summary>
    private static bool HasEnded(SubscriptionState? state)
        => state != null
            && (state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate
                || state == SubscriptionState.TrialEnded);

    private static IReadOnlyList<string> GetMessages(CustomerErrorResponseModel body)
        => body.Errors?.Match<IReadOnlyList<string>>(
            onCustomerError: error => error.Customer == null ? [] : [error.Customer],
            onListOfString: errors => errors,
            otherwise: _ => []) ?? [];

    private BillingException TranslateRead(string operation, SdkException exception)
    {
        switch (exception)
        {
            case SdkConnectionException:
                _logger.LogWarning(exception, "Maxio {Operation} got no answer", operation);
                return Unavailable(exception);
            case ApiException { StatusCode: HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError } api:
                _logger.LogWarning(exception, "Maxio {Operation} failed with status {Status}", operation, (int)api.StatusCode);
                return Unavailable(exception);
            default:
                return ProviderError(operation, exception);
        }
    }

    private BillingException TranslateWrite(string operation, SdkException exception)
    {
        switch (exception)
        {
            // Throttled or not accepting requests: Maxio did not process it.
            case ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } api:
                _logger.LogWarning(exception, "Maxio {Operation} was not accepted: status {Status}", operation, (int)api.StatusCode);
                return Unavailable(exception);

            // A lost connection, a server error, or a success whose body cannot be read: it may have taken effect.
            case SdkConnectionException:
            case ApiException { StatusCode: HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError or < HttpStatusCode.BadRequest }:
                return UnknownOutcome(operation, exception);

            // The refusal is certain; only its detail could not be read.
            case ApiException { StatusCode: HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest }:
                return Rejected(operation, exception, []);

            default:
                return ProviderError(operation, exception);
        }
    }

    private BillingException Rejected(string operation, SdkException exception, IReadOnlyList<string> messages)
    {
        _logger.LogWarning("Maxio {Operation} was rejected: {Errors}", operation, messages);
        var detail = string.Join(" ", messages.Where(m => !string.IsNullOrWhiteSpace(m)));
        return new BillingException(BillingFailure.Rejected,
            detail.Length > 0 ? $"The subscription was refused: {detail}" : "The subscription was refused.", exception);
    }

    private BillingException UnknownOutcome(string operation, Exception? exception = null)
    {
        _logger.LogWarning(exception, "Maxio {Operation} was sent but not confirmed", operation);
        return new BillingException(BillingFailure.OutcomeUnknown, "The billing provider did not confirm the request.", exception);
    }

    private BillingException Unusable(string operation)
    {
        _logger.LogError("Maxio {Operation} answered without the expected data", operation);
        return new BillingException(BillingFailure.ProviderError, "The billing provider returned an unexpected answer.");
    }

    private BillingException ProviderError(string operation, SdkException exception)
    {
        // Includes a refused API key, which is ours to fix and not the shopper's.
        _logger.LogError(exception, "Maxio {Operation} failed with status {Status}", operation, (int?)(exception as ApiException)?.StatusCode);
        return new BillingException(BillingFailure.ProviderError, "The billing provider could not process the request.", exception);
    }

    private static BillingException Unavailable(SdkException exception)
        => new(BillingFailure.Unavailable, "The billing provider is temporarily unavailable. Please try again later.", exception);
}
