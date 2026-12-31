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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>The only class that knows the Maxio SDK's operations, models and errors.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string SiteCacheKey = "Maxio.Site";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    // A create is sent once. What became of one that got no answer is settled by looking it up.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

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

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isTruncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            };
            var batch = await ReadAsync("ListProductsForProductFamily",
                () => _client.ProductFamilies.ListProductsForProductFamily(request, cancellationToken: cancellationToken));

            products.AddRange(batch.Select(item => item.Product));
            if (batch.Count < PageSize)
            {
                isTruncated = false;
                break;
            }
        }

        if (isTruncated)
        {
            _logger.LogWarning("Plan list cut short after {MaxPages} pages of {PageSize}", MaxPages, PageSize);
        }

        var site = await GetSiteAsync(cancellationToken);

        // Without a handle a product cannot be subscribed to, and without a price it cannot be offered honestly.
        var plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.PriceInCents is not null && p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents!.Value,
                site.Currency, p.Interval, p.IntervalUnit?.Value))
            .ToList();
        return new PlanCatalog(plans, isTruncated);
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken));
        if (response is null)
        {
            return null;
        }

        // Never act on somebody else's customer.
        return string.Equals(response.Customer.Reference, reference, StringComparison.Ordinal)
            ? ToCustomer(response.Customer, reference, BillingFailure.ProviderUnavailable)
            : throw UnusableAnswer("ReadCustomerByReference", BillingFailure.ProviderUnavailable);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerOperationRequest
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
        };
        var response = await CreateAsync("CreateCustomer",
            () => _client.Customers.CreateCustomer(request, SendOnce, cancellationToken), CustomerErrors);
        return ToCustomer(response.Customer, customer.Reference, BillingFailure.OutcomeUnknown);
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await ReadAsync("ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken));
        return response
            .Select(item => ToSubscription(item.Subscription, "ListCustomerSubscriptions", BillingFailure.ProviderUnavailable))
            .ToList();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync("FindSubscription", () => _client.Subscriptions.FindSubscription(
            new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken));
        if (response is null)
        {
            return null;
        }

        var subscription = ToSubscription(response.Subscription, "FindSubscription", BillingFailure.ProviderUnavailable);
        return string.Equals(subscription.Reference, reference, StringComparison.Ordinal)
            ? subscription
            : throw UnusableAnswer("FindSubscription", BillingFailure.ProviderUnavailable);
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        var response = await CreateAsync("CreateSubscription", async () =>
        {
            var site = await GetSiteAsync(cancellationToken);
            var request = new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        CustomerId = customerId,
                        ProductHandle = planHandle,
                        Reference = reference,
                        // The shop takes no card, so the shopper is billed by invoice. Sent explicitly because
                        // the default differs per site; its name depends on the site's invoicing architecture.
                        PaymentCollectionMethod = site.UsesLegacyInvoicing ? CollectionMethod.Invoice : CollectionMethod.Remittance
                    }
                }
            };
            return await _client.Subscriptions.CreateSubscription(request, SendOnce, cancellationToken);
        }, SubscriptionErrors);
        return ToSubscription(response.Subscription, "CreateSubscription", BillingFailure.OutcomeUnknown);
    }

    /// <summary>
    /// Site facts that products and subscriptions lack. They refine an answer but are not worth failing it:
    /// when they cannot be read, plans show no currency and the current invoicing architecture is assumed.
    /// </summary>
    private async Task<SiteFacts> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out SiteFacts? cached))
        {
            return cached!;
        }

        try
        {
            var response = await ReadAsync("ReadSite", () => _client.Sites.ReadSite(cancellationToken: cancellationToken));
            var facts = new SiteFacts(response.Site.Currency, response.Site.RelationshipInvoicingEnabled == false);
            _logger.LogInformation("Maxio site read: test site {IsTestSite}, currency {Currency}", response.Site.Test, facts.Currency);
            return _cache.Set(SiteCacheKey, facts, SiteCacheDuration);
        }
        catch (BillingException)
        {
            return new SiteFacts(null, false); // Already logged; not cached, so the next request asks again.
        }
    }

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false, Array.Empty<string>());
        }
    }

    /// <returns>Null only when Maxio clearly answered "not found"; an unreadable answer is a failure.</returns>
    private async Task<T?> FindAsync<T>(string operation, Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: false, Array.Empty<string>());
        }
    }

    private async Task<T> CreateAsync<T>(string operation, Func<Task<T>> call, Func<SdkException, IReadOnlyList<string>> errorsOf)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, isWrite: true, errorsOf(ex));
        }
        catch (OperationCanceledException ex)
        {
            // We stopped waiting; Maxio may have carried on.
            _logger.LogWarning("Maxio {Operation} abandoned: out of time", operation);
            throw new BillingException(BillingFailure.OutcomeUnknown, "The billing provider did not answer in time.", innerException: ex);
        }
    }

    private BillingException Translate(string operation, SdkException exception, bool isWrite, IReadOnlyList<string> errors)
    {
        var status = (exception as ApiException)?.StatusCode;
        var failure = exception switch
        {
            AuthSchemeException => BillingFailure.ProviderUnavailable,
            SdkTimeoutException when !isWrite => BillingFailure.TemporarilyUnavailable,
            SdkConnectionException => isWrite ? BillingFailure.OutcomeUnknown : BillingFailure.ProviderUnavailable,
            _ => (int?)status switch
            {
                429 => BillingFailure.TemporarilyUnavailable,
                // Refused because of what was sent. Only a create carries anything the shopper chose.
                400 or 409 or 422 when isWrite => BillingFailure.Rejected,
                // Answered, but not in a way that says whether the create took effect.
                408 or >= 500 or (>= 200 and < 300) when isWrite => BillingFailure.OutcomeUnknown,
                _ => BillingFailure.ProviderUnavailable
            }
        };

        // The SDK's messages name the method, URL without query, and status: fit for the log, not for the caller.
        var level = failure is BillingFailure.ProviderUnavailable ? LogLevel.Error : LogLevel.Warning;
        _logger.Log(level, "Maxio {Operation} failed as {Failure}, status {Status}: {Error} {ProviderErrors}",
            operation, failure, (int?)status, exception.Message, string.Join("; ", errors));

        var message = failure switch
        {
            BillingFailure.Rejected => "The billing provider refused the request.",
            BillingFailure.TemporarilyUnavailable => "Billing is temporarily unavailable. Please try again shortly.",
            _ => "Billing is currently unavailable."
        };
        return new BillingException(failure, message, errors, exception);
    }

    private static IReadOnlyList<string> SubscriptionErrors(SdkException exception) =>
        exception is ApiException<CreateSubscriptionError> ex && ex.Error.TryGetErrorListResponseModel(out var body)
            ? Present(body.Errors)
            : Array.Empty<string>();

    private static IReadOnlyList<string> CustomerErrors(SdkException exception) =>
        exception is ApiException<CreateCustomerError> ex && ex.Error.TryGetCustomerErrorResponseModel(out var body) && body.Errors is not null
            ? body.Errors.Match(
                onCustomerError: error => Present(new[] { error.Customer }),
                onListOfString: Present,
                otherwise: _ => Array.Empty<string>())
            : Array.Empty<string>();

    private static IReadOnlyList<string> Present(IEnumerable<string?> errors) =>
        errors.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!).ToArray();

    private BillingCustomer ToCustomer(Customer customer, string reference, BillingFailure ifUnusable) =>
        customer.Id is { } id
            ? new BillingCustomer(id, reference)
            : throw UnusableAnswer("Customer", ifUnusable);

    private PlanSubscription ToSubscription(Subscription? subscription, string operation, BillingFailure ifUnusable)
    {
        if (subscription?.Id is not { } id)
        {
            throw UnusableAnswer(operation, ifUnusable);
        }

        var state = subscription.State;
        // Only these are over. Anything else, unknown states included, still counts as a subscription,
        // because the alternative is billing a shopper twice.
        var isEnded = state is not null
            && (state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate
                || state == SubscriptionState.TrialEnded);

        return new PlanSubscription(id,
            subscription.Reference,
            subscription.Customer?.Id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit?.Value,
            state?.Value ?? "unknown",
            isEnded ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            isEnded);
    }

    private BillingException UnusableAnswer(string operation, BillingFailure failure)
    {
        _logger.LogError("Maxio {Operation} returned an unusable answer", operation);
        return new BillingException(failure, "Billing is currently unavailable.");
    }

    private sealed record SiteFacts(string? Currency, bool UsesLegacyInvoicing);
}
