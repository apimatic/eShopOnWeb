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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed record MaxioSite(string? Currency, CollectionMethod? CollectionMethodWithoutCard);

internal sealed record MaxioCustomer(int Id);

internal sealed record MaxioSubscription(string? Reference, int? CustomerId, string? CustomerReference, UserSubscription Details);

/// <summary>
/// The only class that talks to Maxio. Turns SDK models into application types and every SDK failure into a
/// <see cref="BillingProviderException"/> or, for writes, a <see cref="WriteOutcomeUnknownException"/>.
/// </summary>
internal sealed class MaxioGateway
{
    internal const int PlansPerPage = 200;
    internal const int MaxPlanPages = 10;

    private static readonly RequestOptions CustomerWrite = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(8) };
    private static readonly RequestOptions SubscriptionWrite = new() { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(12) };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>The products of the configured family. Prices carry no currency; the site does.</summary>
    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        ReadAsync(nameof(ListPlansAsync), async () =>
        {
            var plans = new List<SubscriptionPlan>();
            for (var page = 1; page <= MaxPlanPages; page++)
            {
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                            Page = page,
                            PerPage = PlansPerPage
                        },
                        cancellationToken: cancellationToken);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    _logger.LogError("Maxio does not know the product family configured in Maxio:ProductFamilyHandle.");
                    throw new BillingProviderException(BillingFailure.Misconfigured, "Subscription plans are not available.", ex);
                }

                plans.AddRange(products
                    .Select(p => p?.Product)
                    .Where(p => p is { ArchivedAt: null } && !string.IsNullOrWhiteSpace(p.Handle))
                    .Select(p => ToPlan(p!)));

                if (products.Count < PlansPerPage)
                {
                    return new SubscriptionPlanList(plans, Truncated: false);
                }
            }

            _logger.LogWarning("The plan list was cut short after {Pages} pages.", MaxPlanPages);
            return new SubscriptionPlanList(plans, Truncated: true);
        });

    public Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        ReadAsync(nameof(ReadSiteAsync), async () =>
        {
            var site = (await _client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;

            // No card is captured, so the invoice is sent to the customer instead of charged automatically.
            // Which value means that depends on the invoicing architecture of the site.
            var collectionMethod = site.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                null => null
            };
            return new MaxioSite(site.Currency, collectionMethod);
        });

    /// <summary>Returns null only when Maxio says there is no such customer.</summary>
    public Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<MaxioCustomer?>(nameof(FindCustomerAsync), async () =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);
                return new MaxioCustomer(response.Customer.Id ?? throw Unusable());
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        });

    public Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName) =>
        WriteAsync(nameof(CreateCustomerAsync), async () =>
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
                                FirstName = firstName,
                                LastName = lastName,
                                Email = email,
                                Reference = reference
                            }
                        }
                    },
                    CustomerWrite);
                return new MaxioCustomer(response.Customer.Id ?? throw new WriteOutcomeUnknownException(nameof(CreateCustomerAsync)));
            }
            catch (ApiException<CreateCustomerError> ex) when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
            {
                var details = body.Errors?.Match<IEnumerable<string?>>(
                    onCustomerError: e => new[] { e.Customer },
                    onListOfString: list => list,
                    otherwise: _ => Array.Empty<string>());
                throw Refused("The billing account could not be created", details, ex);
            }
        });

    public Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<MaxioSubscription>>(nameof(ListSubscriptionsAsync), async () =>
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);
            return response
                .Select(r => r?.Subscription)
                .Where(s => s is not null)
                .Select(s => ToSubscription(s!))
                .ToList();
        });

    /// <summary>Returns null only when Maxio says there is no such subscription.</summary>
    public Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        ReadAsync<MaxioSubscription?>(nameof(FindSubscriptionAsync), async () =>
        {
            try
            {
                var response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
                return ToSubscription(response.Subscription ?? throw Unusable());
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }
        });

    public Task<MaxioSubscription> CreateSubscriptionAsync(string reference, int customerId, string planHandle, CollectionMethod? collectionMethod) =>
        WriteAsync(nameof(CreateSubscriptionAsync), async () =>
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
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = reference,
                                PaymentCollectionMethod = collectionMethod
                            }
                        }
                    },
                    SubscriptionWrite);
                return response.Subscription is { Id: not null } subscription
                    ? ToSubscription(subscription)
                    : throw new WriteOutcomeUnknownException(nameof(CreateSubscriptionAsync));
            }
            catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw Refused("The subscription could not be created", body.Errors, ex);
            }
        });

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw KnownFailure(operation, ex) ?? Unavailable(operation, ex);
        }
    }

    /// <summary>
    /// Writes take no cancellation token on purpose: a shopper closing the page must not abandon one half-way.
    /// Their own timeout bounds them.
    /// </summary>
    private async Task<T> WriteAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            if (KnownFailure(operation, ex) is { } known)
            {
                throw known;
            }

            // Only a 4xx says that nothing was written. A timeout, a lost connection, a 5xx or an unreadable
            // success may all have come after Maxio acted.
            if (ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout } refusal)
            {
                _logger.LogWarning("Maxio refused {Operation} with status {Status}.", operation, (int)refusal.StatusCode);
                throw new BillingProviderException(BillingFailure.Rejected, "The billing provider refused the request.", ex);
            }

            _logger.LogWarning(ex, "The outcome of {Operation} is unknown.", operation);
            throw new WriteOutcomeUnknownException(operation, ex);
        }
    }

    /// <summary>Failures that mean the same for reads and writes: ours to fix, and nothing was processed.</summary>
    private BillingProviderException? KnownFailure(string operation, SdkException exception)
    {
        switch (exception)
        {
            case AuthSchemeException:
            case ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                _logger.LogError(exception, "Maxio refused our credentials for {Operation}. Check Maxio:ApiKey and the site.", operation);
                return new BillingProviderException(BillingFailure.Misconfigured, "Billing is not available.", exception);

            case ApiException { StatusCode: HttpStatusCode.TooManyRequests }:
                _logger.LogWarning("Maxio throttled {Operation}.", operation);
                return new BillingProviderException(BillingFailure.Throttled, "Billing is busy. Try again shortly.", exception);

            default:
                return null;
        }
    }

    private BillingProviderException Unavailable(string operation, SdkException exception)
    {
        _logger.LogWarning(exception, "Maxio could not answer {Operation}.", operation);
        return new BillingProviderException(BillingFailure.Unavailable, "Billing is temporarily unavailable.", exception);
    }

    private static BillingProviderException Unusable() =>
        new(BillingFailure.Unavailable, "The billing provider returned an incomplete answer.");

    private BillingProviderException Refused(string what, IEnumerable<string?>? details, ApiException exception)
    {
        _logger.LogWarning("{What}: Maxio answered {Status}.", what, (int)exception.StatusCode);
        var reasons = string.Join("; ", (details ?? Array.Empty<string>()).Where(d => !string.IsNullOrWhiteSpace(d)));
        return new BillingProviderException(BillingFailure.Rejected, reasons.Length == 0 ? $"{what}." : $"{what}: {reasons}", exception);
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
        product.Description,
        product.PriceInCents,
        Currency: null,
        product.Interval,
        product.IntervalUnit?.Value,
        RequiresPaymentMethod: product.RequireCreditCard == true);

    private static MaxioSubscription ToSubscription(Subscription subscription)
    {
        // Only these states are final. Anything else, including a state added later, counts as live, so that
        // it blocks a second subscription instead of allowing one.
        var isLive = subscription.State is not { } state
            || !(state == SubscriptionState.Canceled
                || state == SubscriptionState.Expired
                || state == SubscriptionState.FailedToCreate
                || state == SubscriptionState.TrialEnded);

        return new MaxioSubscription(
            subscription.Reference,
            subscription.Customer?.Id,
            subscription.Customer?.Reference,
            new UserSubscription(
                subscription.Id,
                subscription.Product?.Handle,
                subscription.Product?.Name,
                subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
                subscription.Currency,
                subscription.Product?.Interval,
                subscription.Product?.IntervalUnit?.Value,
                subscription.State?.Value,
                isLive,
                isLive ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
                subscription.CancelAtEndOfPeriod == true,
                subscription.CreatedAt));
    }
}
