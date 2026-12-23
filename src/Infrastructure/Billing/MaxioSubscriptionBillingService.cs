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
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing about plans, customers
/// or subscriptions is stored locally; the only local state is the claim that serialises writes.
/// </summary>
/// <remarks>
/// A customer is found by its reference (the shop user name) and a subscription by listing that customer's
/// subscriptions, so repeating a request after a restart, a failure or a double click creates nothing new.
/// </remarks>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string CustomerLastName = "eShopOnWeb";
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UnknownOutcomeCooldown = TimeSpan.FromMinutes(1);

    // The SDK must never resend a write: the provider may already have acted on the first attempt.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IBillingClaimStore _claims;
    private readonly MaxioSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioAdvancedBillingClient client,
        IBillingClaimStore claims,
        IOptions<MaxioSettings> settings,
        TimeProvider clock,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
    }

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            return await ReadCatalogAsync(budget.Token);
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "list plans");
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Shopper shopper,
        CancellationToken cancellationToken = default)
    {
        using var budget = StartBudget(cancellationToken);
        try
        {
            var customerId = await FindCustomerIdAsync(shopper.UserName, budget.Token);
            if (customerId is null)
            {
                return Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await ListSubscriptionsAsync(customerId.Value, budget.Token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).Select(ToView).ToList();
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "list subscriptions");
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // The plan must be one this shop offers. Checked before anything is claimed or written.
            SubscriptionPlan plan;
            using (var budget = StartBudget(cancellationToken))
            {
                var catalog = await ReadCatalogAsync(budget.Token);
                plan = catalog.Plans.FirstOrDefault(p => SameHandle(p.Handle, planHandle))
                    ?? throw new BillingException(BillingFailure.PlanNotFound,
                        $"There is no subscription plan '{planHandle}'.");
            }

            var customerId = await EnsureCustomerAsync(shopper, cancellationToken);
            if (customerId is null)
            {
                return new SubscribeResult(SubscribeOutcome.Unconfirmed, null);
            }

            return await EnsureSubscriptionAsync(shopper, customerId.Value, plan.Handle, cancellationToken);
        }
        catch (Exception ex) when (IsProviderFailure(ex, cancellationToken))
        {
            throw Translate(ex, "subscribe");
        }
    }

    /// <returns>The Maxio customer id, or null when it is unknown whether the customer was created.</returns>
    private async Task<int?> EnsureCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        using (var budget = StartBudget(cancellationToken))
        {
            var existing = await FindCustomerIdAsync(shopper.UserName, budget.Token);
            if (existing is not null)
            {
                return existing;
            }
        }

        var claim = await AcquireAsync($"customer:{shopper.UserId}", cancellationToken);
        BillingClaimStatus? settleAs = null;

        // From here on, a caller going away must not abandon a write half way.
        using var work = new CancellationTokenSource(RequestBudget, _clock);
        try
        {
            // Read again: the previous holder of the claim may have just created it.
            var customerId = await FindCustomerIdAsync(shopper.UserName, work.Token)
                ?? await CreateCustomerAsync(shopper, work.Token);
            settleAs = customerId is null ? BillingClaimStatus.Unknown : BillingClaimStatus.Completed;
            return customerId;
        }
        finally
        {
            await FinishClaimAsync(claim, settleAs);
        }
    }

    private async Task<int?> CreateCustomerAsync(Shopper shopper, CancellationToken cancellationToken)
    {
        var atSign = shopper.UserName.IndexOf('@');
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    // Identity holds no person name, and Maxio requires one.
                    FirstName = atSign > 0 ? shopper.UserName[..atSign] : shopper.UserName,
                    LastName = CustomerLastName,
                    Email = shopper.Email,
                    Reference = shopper.UserName
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, NoRetry, cancellationToken);
            if (response.Customer.Id is int id)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}.", id, shopper.UserId);
                return id;
            }
            _logger.LogError("Maxio accepted a customer for user {UserId} but returned no id.", shopper.UserId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio allows one customer per reference, so it may exist already.
            using var reread = new CancellationTokenSource(ReconciliationBudget, _clock);
            var existing = await FindCustomerIdAsync(shopper.UserName, reread.Token);
            if (existing is not null)
            {
                return existing;
            }
            throw;
        }
        catch (Exception ex) when (IsOutcomeUnknown(ex))
        {
            _logger.LogError(ex, "Creating a Maxio customer for user {UserId} had an unknown outcome.", shopper.UserId);
        }

        // The customer may exist: look for it by its reference before reporting anything.
        using var reconciliation = new CancellationTokenSource(ReconciliationBudget, _clock);
        return await TryReconcileAsync(() => FindCustomerIdAsync(shopper.UserName, reconciliation.Token));
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(Shopper shopper, int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var claim = await AcquireAsync($"subscription:{shopper.UserId}:{planHandle}", cancellationToken);

        // Until this attempt learns something, an earlier unknown outcome stays unknown.
        var earlierOutcomeUnknown = claim.PreviousStatus == BillingClaimStatus.Unknown;
        BillingClaimStatus? settleAs = earlierOutcomeUnknown ? BillingClaimStatus.Unknown : null;
        var settledAt = earlierOutcomeUnknown ? claim.PreviousUpdatedAt : null;

        // From here on, a caller going away must not abandon a write half way.
        using var work = new CancellationTokenSource(RequestBudget, _clock);
        try
        {
            var subscriptions = await ListSubscriptionsAsync(customerId, work.Token);
            var current = FindLive(subscriptions, planHandle);
            if (current is not null)
            {
                (settleAs, settledAt) = (BillingClaimStatus.Completed, null);
                _logger.LogInformation("User {UserId} already holds Maxio subscription {SubscriptionId} to {Plan}.",
                    shopper.UserId, current.Id, planHandle);
                return new SubscribeResult(SubscribeOutcome.AlreadySubscribed, ToView(current));
            }

            if (earlierOutcomeUnknown && _clock.GetUtcNow() - claim.PreviousUpdatedAt < UnknownOutcomeCooldown)
            {
                // The earlier create may still be on its way; creating now could duplicate it.
                return new SubscribeResult(SubscribeOutcome.Unconfirmed, null);
            }

            // The same for concurrent or repeated attempts; new once an earlier subscription has ended.
            var endedCount = subscriptions.Count(s => SameHandle(s.Product?.Handle, planHandle));
            var reference = $"{shopper.UserName}:{planHandle}:{endedCount}";
            await _claims.RecordReferenceAsync(claim, reference, work.Token);

            (settleAs, settledAt) = (null, null);
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // No card is captured, so bill by invoice. Without this Maxio expects to charge a
                            // stored payment method and refuses a priced plan when there is none.
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                }, NoRetry, work.Token);

                if (response.Subscription is { } created)
                {
                    settleAs = BillingClaimStatus.Completed;
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {Plan} for user {UserId}.",
                        created.Id, planHandle, shopper.UserId);
                    return new SubscribeResult(SubscribeOutcome.Created, ToView(created));
                }
                _logger.LogError("Maxio accepted a subscription for user {UserId} but returned none.", shopper.UserId);
            }
            catch (Exception ex) when (IsOutcomeUnknown(ex))
            {
                _logger.LogError(ex, "Creating a subscription to {Plan} for user {UserId} had an unknown outcome.",
                    planHandle, shopper.UserId);
            }

            // Settle the outcome from what Maxio holds, on a budget of its own.
            settleAs = BillingClaimStatus.Unknown;
            using var reconciliation = new CancellationTokenSource(ReconciliationBudget, _clock);
            var found = await TryReconcileAsync(() => FindByReferenceAsync(reference, reconciliation.Token))
                ?? await TryReconcileAsync(async () =>
                    FindLive(await ListSubscriptionsAsync(customerId, reconciliation.Token), planHandle));
            if (found is null)
            {
                return new SubscribeResult(SubscribeOutcome.Unconfirmed, null);
            }

            settleAs = BillingClaimStatus.Completed;
            return new SubscribeResult(SubscribeOutcome.Created, ToView(found));
        }
        finally
        {
            await FinishClaimAsync(claim, settleAs, settledAt);
        }
    }

    private async Task<PlanCatalog> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var isTruncated = false;

        for (var page = 1; ; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: cancellationToken);

            foreach (var product in products.Select(p => p.Product))
            {
                if (product.ArchivedAt is null
                    && !string.IsNullOrWhiteSpace(product.Handle)
                    && product.PriceInCents is long priceInCents)
                {
                    plans.Add(new SubscriptionPlan(product.Handle, product.Name ?? product.Handle, product.Description,
                        priceInCents, product.Interval, product.IntervalUnit?.Value));
                }
            }

            if (products.Count < PageSize)
            {
                break;
            }
            if (page == MaxPages)
            {
                isTruncated = true;
                _logger.LogWarning("The plan list was cut short after {Pages} pages.", MaxPages);
                break;
            }
        }

        return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ToList(), isTruncated);
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: cancellationToken);

            return response.Customer.Id
                ?? throw new BillingException(BillingFailure.ProviderUnavailable,
                    "The billing provider returned an unusable response.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cancellationToken);

        return responses.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> TryReconcileAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            _logger.LogError(ex, "Could not read back the outcome of a billing write.");
            return default!;
        }
    }

    /// <summary>Takes the claim, waiting a while for a concurrent request (a double click) to finish.</summary>
    private async Task<BillingClaimLease> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var deadline = _clock.GetUtcNow() + ClaimWait;
        while (true)
        {
            var claim = await _claims.TryAcquireAsync(key, cancellationToken);
            if (claim is not null)
            {
                return claim;
            }
            if (_clock.GetUtcNow() >= deadline)
            {
                throw new BillingException(BillingFailure.InProgress,
                    "A subscription request is already in progress. Try again in a moment.");
            }
            await Task.Delay(ClaimPollInterval, _clock, cancellationToken);
        }
    }

    /// <param name="claim">The claim to give up.</param>
    /// <param name="settleAs">Null when nothing was written, which removes the claim.</param>
    /// <param name="settledAt">Keeps the age of an earlier unknown outcome.</param>
    private Task FinishClaimAsync(BillingClaimLease claim, BillingClaimStatus? settleAs, DateTimeOffset? settledAt = null) =>
        settleAs is BillingClaimStatus status
            ? _claims.SettleAsync(claim, status, settledAt, CancellationToken.None)
            : _claims.ReleaseAsync(claim, CancellationToken.None);

    private CancellationTokenSource StartBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);
        return budget;
    }

    /// <summary>True when a write may have reached Maxio although no usable answer came back.</summary>
    private static bool IsOutcomeUnknown(Exception ex) => ex switch
    {
        SdkConnectionException or OperationCanceledException => true,
        ResponseDeserializationException d when (int)d.StatusCode is >= 200 and < 300 => true,
        ApiException a => a.StatusCode == HttpStatusCode.RequestTimeout || (int)a.StatusCode >= 500,
        _ => false
    };

    private static bool IsProviderFailure(Exception ex, CancellationToken callerToken) =>
        ex is SdkException || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    private BillingException Translate(Exception ex, string operation)
    {
        var status = (ex as ApiException)?.StatusCode;
        var failure = ex switch
        {
            ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => BillingFailure.Rejected,
            ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout } => BillingFailure.ProviderBusy,
            SdkTimeoutException or OperationCanceledException => BillingFailure.ProviderBusy,
            _ => BillingFailure.ProviderUnavailable
        };
        var providerErrors = ex is ApiException apiException ? DescribeErrors(apiException) : null;

        _logger.Log(failure == BillingFailure.Rejected ? LogLevel.Warning : LogLevel.Error, ex,
            "Maxio call failed while trying to {Operation}. Status: {Status}. Errors: {ProviderErrors}",
            operation, (int?)status, providerErrors);

        var message = failure switch
        {
            BillingFailure.Rejected => providerErrors is null
                ? "The billing provider rejected the request."
                : $"The billing provider rejected the request: {providerErrors}",
            BillingFailure.ProviderBusy => "The billing provider is not responding in time. Try again later.",
            _ => "The billing provider is unavailable."
        };

        return new BillingException(failure, message, ex);
    }

    private static string? DescribeErrors(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> subscription
                when subscription.Error.TryGetErrorListResponseModel(out var list):
                return string.Join("; ", list.Errors);

            case ApiException<CreateCustomerError> customer
                when customer.Error.TryGetCustomerErrorResponseModel(out var body):
                return body.Errors?.Match(
                    onCustomerError: e => e.Customer,
                    onListOfString: e => string.Join("; ", e),
                    otherwise: _ => null);

            default:
                return null;
        }
    }

    private static bool SameHandle(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>The newest subscription to the plan that has not ended. Unrecognised states count as not ended.</summary>
    private static Subscription? FindLive(IEnumerable<Subscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => SameHandle(s.Product?.Handle, planHandle) && !HasEnded(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    private static bool HasEnded(SubscriptionState? state) =>
        state is not null
        && (state == SubscriptionState.Canceled
            || state == SubscriptionState.Expired
            || state == SubscriptionState.FailedToCreate
            || state == SubscriptionState.TrialEnded);

    private static CustomerSubscription ToView(Subscription s) => new(
        s.Id,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value,
        HasEnded(s.State) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CreatedAt);
}
