using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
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
using Sdk = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// The only place that talks to Maxio. SDK types and SDK exceptions do not leave it.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private const string ProviderFailureMessage = "The billing provider could not process the request.";

    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromHours(1);

    // A resent write could create a second record, so these are sent once whatever the client's defaults are.
    private static readonly RequestOptions CreateCustomerOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(10) };
    private static readonly RequestOptions CreateSubscriptionOnce = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(25) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
        Scope = DescribeSite(_settings);
    }

    public string Scope { get; }

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        var isTruncated = false;

        for (var page = 1; ; page++)
        {
            var products = await ListProductsAsync(page, cancellationToken);
            foreach (var product in products.Select(p => p?.Product))
            {
                // Without a handle a product cannot be subscribed to, so it is not an offer.
                if (product?.Handle is { Length: > 0 } handle && product.ArchivedAt == null && product.PriceInCents is long price)
                {
                    plans.Add(new SubscriptionPlan(handle, product.Name ?? handle, product.Description, price,
                        (await site)?.Currency, product.Interval, product.IntervalUnit?.Value, product.RequireCreditCard == true));
                }
            }

            if (products.Count < PlansPerPage)
            {
                break;
            }
            if (page == MaxPlanPages)
            {
                isTruncated = true;
                _logger.LogWarning("Maxio returned more than {MaxPlans} plans; the rest were not read", PlansPerPage * MaxPlanPages);
                break;
            }
        }

        await site;
        return new SubscriptionPlanCatalog(plans, isTruncated);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
            return MapCustomer(response, reference) ?? throw UnusableAnswer("customer lookup");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false);
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer)
    {
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new Sdk.CreateCustomerRequest
                    {
                        Customer = new Sdk.CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference
                        }
                    }
                },
                CreateCustomerOnce, CancellationToken.None);
            return MapCustomer(response, customer.Reference) ?? throw UnknownOutcome();
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Translate(ex, isWrite: true, ex.Error.Match(
                onCustomerErrorResponseModel: body => DescribeErrors(body.Errors),
                otherwise: _ => Array.Empty<string>()));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: true);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
            return response
                .Select(item => MapSubscription(item?.Subscription))
                .OfType<CustomerSubscription>()
                .ToList();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false);
        }
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, string customerReference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);

            var owner = response.Subscription?.Customer?.Reference;
            if (response.Subscription?.Reference != reference || (owner != null && owner != customerReference))
            {
                throw UnusableAnswer("subscription lookup");
            }
            return MapSubscription(response.Subscription) ?? throw UnusableAnswer("subscription lookup");
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false);
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference)
    {
        var collectionMethod = plan.RequiresPaymentMethod ? null : await GetCardlessCollectionMethodAsync();
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new Sdk.CreateSubscriptionRequest
                    {
                        Subscription = new Sdk.CreateSubscription
                        {
                            CustomerId = customerId,
                            ProductHandle = plan.Handle,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod
                        }
                    }
                },
                CreateSubscriptionOnce, CancellationToken.None);
            return MapSubscription(response.Subscription) ?? throw UnknownOutcome();
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Translate(ex, isWrite: true, ex.Error.Match(
                onErrorListResponseModel: body => body.Errors,
                otherwise: _ => Array.Empty<string>()));
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: true);
        }
    }

    private async Task<IReadOnlyList<Sdk.ProductResponse>> ListProductsAsync(int page, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlansPerPage,
                    IncludeArchived = false
                },
                cancellationToken: cancellationToken);
        }
        catch (SdkException ex)
        {
            if (ex is ApiException { StatusCode: HttpStatusCode.NotFound })
            {
                _logger.LogError("Maxio has no product family with the handle in Maxio:ProductFamilyHandle");
            }
            throw Translate(ex, isWrite: false);
        }
    }

    // The shop takes no cards. Left to its default a site may try to charge one and refuse the subscription, so ask
    // for an invoice instead. What that is called depends on the invoicing architecture the site runs on.
    private async Task<CollectionMethod?> GetCardlessCollectionMethodAsync() =>
        (await GetSiteAsync(CancellationToken.None))?.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => null
        };

    // Null when it cannot be read. Everything else still works then: plans are listed without a currency and
    // subscriptions fall back to the site's default collection method.
    private async Task<Sdk.Site?> GetSiteAsync(CancellationToken cancellationToken)
    {
        var key = $"{nameof(MaxioBillingGateway)}:site:{Scope}";
        if (_cache.TryGetValue(key, out Sdk.Site? site))
        {
            return site;
        }

        try
        {
            site = (await _client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;
        }
        catch (SdkException ex)
        {
            _logger.LogWarning(ex, "Could not read the site settings from Maxio");
            return null;
        }

        return _cache.Set(key, site, SiteCacheDuration);
    }

    private static BillingCustomer? MapCustomer(Sdk.CustomerResponse response, string reference) =>
        response.Customer.Id is int id && response.Customer.Reference == reference ? new BillingCustomer(id, reference) : null;

    private static CustomerSubscription? MapSubscription(Sdk.Subscription? subscription)
    {
        if (subscription?.Id is not int id)
        {
            return null;
        }

        var product = subscription.Product;
        var isEnded = IsEnded(subscription.State);
        var hasNextCharge = !isEnded && subscription.CancelAtEndOfPeriod != true;
        return new CustomerSubscription(
            id,
            subscription.Reference,
            product?.Handle,
            product?.Name,
            // What this subscriber pays, which can differ from the plan's current price.
            subscription.ProductPriceInCents ?? product?.PriceInCents,
            subscription.Currency,
            product?.Interval,
            product?.IntervalUnit?.Value,
            subscription.State?.Value ?? "unknown",
            isEnded,
            subscription.State == SubscriptionState.Pending,
            hasNextCharge ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            subscription.CreatedAt);
    }

    // On-hold and suspended subscriptions can become active again, and a state this version does not know might be
    // live, so only these four allow the shopper to subscribe to the same plan again.
    private static bool IsEnded(SubscriptionState? state) =>
        state == SubscriptionState.Canceled ||
        state == SubscriptionState.Expired ||
        state == SubscriptionState.FailedToCreate ||
        state == SubscriptionState.TrialEnded;

    private static IReadOnlyList<string> DescribeErrors(Sdk.AnyOf.ErrorsCustomerErrorResponse? errors) =>
        errors?.Match(
            onCustomerError: error => error.Customer is { } message ? new[] { message } : Array.Empty<string>(),
            onListOfString: messages => messages,
            otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>();

    private BillingException Translate(SdkException exception, bool isWrite, IReadOnlyList<string>? details = null)
    {
        var status = (exception as ApiException)?.StatusCode;
        var failure = Classify(exception, status, isWrite);

        // The query is left out: it can carry references. Our own message to the caller never includes the SDK's.
        var level = failure is BillingFailure.Rejected or BillingFailure.Unavailable ? LogLevel.Warning : LogLevel.Error;
        _logger.Log(level, exception, "Maxio call {Method} {Path} failed with status {Status}: {Failure}. {Details}",
            exception.Method, exception.RequestUri.AbsolutePath, (int?)status, failure, string.Join("; ", details ?? Array.Empty<string>()));

        return new BillingException(failure, failure switch
        {
            BillingFailure.Rejected when details is { Count: > 0 } => string.Join(" ", details),
            BillingFailure.Rejected => "The billing provider refused the request.",
            BillingFailure.Unavailable => "Billing is temporarily unavailable. Please try again shortly.",
            _ => ProviderFailureMessage
        }, exception);
    }

    private static BillingFailure Classify(SdkException exception, HttpStatusCode? status, bool isWrite)
    {
        var lost = isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.ProviderFailure;
        return exception switch
        {
            // Nothing was sent: our credentials are missing.
            AuthSchemeException => BillingFailure.ProviderFailure,
            SdkConnectionException => lost,
            _ => (int?)status switch
            {
                // Our credentials or our setup, never the shopper's.
                401 or 403 or 404 => BillingFailure.ProviderFailure,
                429 => BillingFailure.Unavailable,
                408 => lost,
                >= 400 and < 500 => isWrite ? BillingFailure.Rejected : BillingFailure.ProviderFailure,
                // Server errors, and success answers that could not be read.
                _ => lost
            }
        };
    }

    private BillingException UnusableAnswer(string operation)
    {
        _logger.LogError("Maxio answered a {Operation} with a record that is not the one asked for", operation);
        return new BillingException(BillingFailure.ProviderFailure, ProviderFailureMessage);
    }

    private BillingException UnknownOutcome()
    {
        _logger.LogError("Maxio accepted a write but its answer did not contain the record");
        return new BillingException(BillingFailure.OutcomeUnknown, ProviderFailureMessage);
    }

    private static string DescribeSite(MaxioSettings settings)
    {
        var site = string.IsNullOrWhiteSpace(settings.BaseUrl) ? settings.Subdomain! : settings.BaseUrl;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(site.Trim().TrimEnd('/').ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLower(CultureInfo.InvariantCulture);
    }
}
