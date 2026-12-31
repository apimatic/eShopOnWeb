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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed record MaxioCustomer(int Id, string Reference);

/// <param name="Currency">ISO code of the site's currency.</param>
/// <param name="UsesRelationshipInvoicing">Which of Maxio's two invoicing architectures the site is on.</param>
internal sealed record MaxioSite(string? Currency, bool? UsesRelationshipInvoicing);

internal sealed record MaxioPlanPage(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);

/// <summary>
/// The only class that talks to Maxio. It turns SDK models into ours and every SDK failure into a
/// <see cref="SubscriptionBillingException"/>, so that nothing else has to know the SDK.
/// </summary>
internal sealed class MaxioGateway
{
    private const int PlansPerPage = 200; // the most Maxio returns per page
    private const int MaxPlanPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly BillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        BillingTimings timings,
        TimeProvider clock,
        ILogger<MaxioGateway> logger)
    {
        _client = client;
        _settings = settings;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The plans of the configured product family that can be subscribed to by handle.</summary>
    public Task<MaxioPlanPage> ListPlansAsync(CancellationToken cancellationToken) => ReadAsync(async () =>
    {
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<int>();

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.Value.ProductFamilyHandle!.Trim(),
                    Page = page,
                    PerPage = PlansPerPage
                },
                cancellationToken: cancellationToken);

            var fresh = products.Select(p => p.Product).Where(p => p.Id is int id && seen.Add(id)).ToList();
            plans.AddRange(fresh
                .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(ToPlan));

            if (products.Count < PlansPerPage)
            {
                return new MaxioPlanPage(plans, IsPartial: false);
            }

            if (fresh.Count == 0)
            {
                break; // a full page without anything new: paging is not getting us any further
            }
        }

        _logger.LogWarning("The Maxio plan list was cut short after {PlanCount} plans", plans.Count);
        return new MaxioPlanPage(plans, IsPartial: true);
    });

    public Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) => ReadAsync(async () =>
    {
        var site = (await _client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;
        return new MaxioSite(site.Currency, site.RelationshipInvoicingEnabled);
    });

    /// <summary>Returns null only when Maxio says there is no such customer.</summary>
    public Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) => ReadAsync(async () =>
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return ToCustomer(response, reference, isWrite: false);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    });

    public Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email) =>
        WriteAsync(async (options, cancellationToken) =>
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
                    options,
                    cancellationToken);
                return ToCustomer(response, reference, isWrite: true);
            }
            catch (ApiException<CreateCustomerError> ex)
                when (ex.Error.TryGetCustomerErrorResponseModel(out var body))
            {
                throw Rejected(ex, MessagesOf(body));
            }
        });

    public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<ShopperSubscription>>(async () =>
        {
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);
            return responses.Select(r => ToSubscription(r.Subscription, isWrite: false)).ToList();
        });

    /// <summary>
    /// Returns null only when Maxio says there is no such subscription. A subscription that Maxio is still
    /// creating is neither there nor absent, and is reported as such.
    /// </summary>
    public Task<ShopperSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) => ReadAsync(async () =>
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            RequireReference(response.Subscription?.Reference, reference, isWrite: false);
            var subscription = ToSubscription(response.Subscription, isWrite: false);
            return subscription.IsBeingCreated ? throw BeingCreated(outcomeUnknown: false) : subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    });

    /// <param name="site">Null when it could not be read; the current invoicing architecture is then assumed.</param>
    public Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, MaxioSite? site) =>
        WriteAsync(async (options, cancellationToken) =>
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
                                // No card is collected here, so the shopper is billed by invoice. Without this
                                // Maxio tries to charge a card right away and refuses the subscription.
                                PaymentCollectionMethod = site?.UsesRelationshipInvoicing == false
                                    ? CollectionMethod.Invoice
                                    : CollectionMethod.Remittance
                            }
                        }
                    },
                    options,
                    cancellationToken);
                var subscription = ToSubscription(response.Subscription, isWrite: true);
                return subscription.IsBeingCreated ? throw BeingCreated(outcomeUnknown: true) : subscription;
            }
            catch (ApiException<CreateSubscriptionError> ex)
                when (ex.Error.TryGetErrorListResponseModel(out var body))
            {
                throw Rejected(ex, body.Errors);
            }
        });

    private async Task<T> ReadAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: false);
        }
    }

    /// <summary>
    /// One attempt only: the SDK would otherwise send a POST again on some statuses. The deadline is our
    /// own, because a caller who goes away must not cut off a write half-way.
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<RequestOptions, CancellationToken, Task<T>> call)
    {
        // Slightly longer than the attempt itself: a safety net for whatever that timeout does not cover.
        using var deadline = new CancellationTokenSource(_timings.Write + TimeSpan.FromSeconds(2), _clock);

        try
        {
            return await call(new RequestOptions { MaxRetries = 0, Timeout = _timings.Write }, deadline.Token);
        }
        catch (SdkException ex)
        {
            throw Translate(ex, isWrite: true);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionBillingException(SubscriptionBillingError.ProviderTimeout,
                "The billing provider did not answer in time.", outcomeUnknown: true, ex);
        }
    }

    private SubscriptionBillingException Translate(SdkException exception, bool isWrite)
    {
        switch (exception)
        {
            case AuthSchemeException:
                _logger.LogError(exception, "Maxio credentials are missing or could not be applied");
                return Failure(SubscriptionBillingError.ProviderRefusedUs, false);

            case ApiException api:
                return TranslateStatus(api, (int)api.StatusCode, isWrite);

            case SdkTimeoutException:
                _logger.LogWarning(exception, "Maxio did not answer {Method} in time", exception.Method);
                return Failure(SubscriptionBillingError.ProviderTimeout, isWrite);

            default:
                _logger.LogWarning(exception, "Maxio could not be reached for {Method}", exception.Method);
                return Failure(SubscriptionBillingError.ProviderUnavailable, isWrite);
        }

        SubscriptionBillingException Failure(SubscriptionBillingError error, bool outcomeUnknown) => new(error,
            error == SubscriptionBillingError.ProviderTimeout
                ? "The billing provider did not answer in time."
                : "The billing provider is currently unavailable.",
            outcomeUnknown,
            exception);
    }

    private SubscriptionBillingException TranslateStatus(ApiException exception, int status, bool isWrite)
    {
        switch (status)
        {
            case (int)HttpStatusCode.TooManyRequests:
                _logger.LogWarning("Maxio is rate limiting us on {Method}", exception.Method);
                return new SubscriptionBillingException(SubscriptionBillingError.TryAgainLater,
                    "The billing provider is busy. Please try again shortly.", innerException: exception);

            // A refusal whose explanation could not be read is still a refusal.
            case (int)HttpStatusCode.UnprocessableEntity when isWrite:
                return Rejected(exception, []);

            // An unreadable success, a server fault or a request timeout: a write may have been carried out.
            case < 400 or >= 500 or (int)HttpStatusCode.RequestTimeout:
                _logger.LogError(exception, "Maxio answered {Method} with {StatusCode} and no usable result",
                    exception.Method, status);
                return new SubscriptionBillingException(SubscriptionBillingError.ProviderUnavailable,
                    "The billing provider is currently unavailable.", outcomeUnknown: isWrite, exception);

            // 401/403: our credentials. 404: the product family is not on this site. Nothing the caller can fix.
            default:
                _logger.LogError(exception,
                    "Maxio refused {Method} with {StatusCode}; check the Maxio settings (API key, site, product family handle)",
                    exception.Method, status);
                return new SubscriptionBillingException(SubscriptionBillingError.ProviderRefusedUs,
                    "The billing provider is currently unavailable.", innerException: exception);
        }
    }

    private SubscriptionBillingException Rejected(ApiException exception, IEnumerable<string> messages)
    {
        var detail = string.Join(" ", messages.Where(m => !string.IsNullOrWhiteSpace(m)));
        _logger.LogWarning("Maxio rejected {Method} with {StatusCode}", exception.Method, (int)exception.StatusCode);
        return new SubscriptionBillingException(SubscriptionBillingError.Rejected,
            detail.Length > 0 ? detail : "The billing provider rejected the request.", innerException: exception);
    }

    private static IEnumerable<string> MessagesOf(CustomerErrorResponseModel body) =>
        body.Errors?.Match<IEnumerable<string>>(
            onCustomerError: e => e.Customer is null ? [] : [e.Customer],
            onListOfString: list => list,
            otherwise: _ => []) ?? [];

    private MaxioCustomer ToCustomer(CustomerResponse response, string reference, bool isWrite)
    {
        RequireReference(response.Customer.Reference, reference, isWrite);
        return new MaxioCustomer(response.Customer.Id ?? throw Unusable("a customer without an id", isWrite), reference);
    }

    private ShopperSubscription ToSubscription(Subscription? subscription, bool isWrite)
    {
        if (subscription?.Id is not int id || subscription.State is null)
        {
            throw Unusable("a subscription without an id or a state", isWrite);
        }

        var state = subscription.State.Value;
        return new ShopperSubscription
        {
            Id = id,
            State = state,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // What this shopper pays; the plan's own price may have changed since.
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            NextBillingDate = ShopperSubscription.IsEndedState(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static SubscriptionPlan ToPlan(Product product) => new()
    {
        Handle = product.Handle!,
        Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit?.Value,
        TrialPriceInCents = product.TrialPriceInCents,
        SetupFeeInCents = product.InitialChargeInCents,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private void RequireReference(string? actual, string expected, bool isWrite)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw Unusable("a record with a different reference than ours", isWrite);
        }
    }

    private static SubscriptionBillingException BeingCreated(bool outcomeUnknown) =>
        new(SubscriptionBillingError.TryAgainLater, "The subscription is still being created.", outcomeUnknown);

    private SubscriptionBillingException Unusable(string what, bool isWrite)
    {
        _logger.LogError("Maxio returned {What}", what);
        return new SubscriptionBillingException(SubscriptionBillingError.ProviderUnavailable,
            "The billing provider is currently unavailable.", outcomeUnknown: isWrite);
    }
}
