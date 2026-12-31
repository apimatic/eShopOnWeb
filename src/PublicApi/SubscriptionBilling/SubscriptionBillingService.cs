using System;
using System.Collections.Generic;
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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The only code that talks to the Maxio SDK.
/// </summary>
/// <remarks>
/// The eShop user is tied to a Maxio customer by a reference derived from the user name, so the link
/// survives a restart with no local data. Every create follows "claim, call, record": the claim is a
/// primary key in the app's database, so a second caller is stopped before it reaches Maxio. Creates are
/// never retried; when the outcome of one is unknown, Maxio is asked what happened.
/// </remarks>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Upper bound for all the Maxio calls made on behalf of one request.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(10);

    // How long an unsettled claim blocks a new attempt once Maxio shows no result for it.
    public static readonly TimeSpan PendingClaimLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UnknownClaimLifetime = TimeSpan.FromMinutes(1);

    // How long a duplicate request waits for the first one to finish before answering "in progress".
    private static readonly TimeSpan ConcurrentWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ConcurrentPoll = TimeSpan.FromMilliseconds(500);

    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 5;

    private const string OutcomeUnknownMessage =
        "The billing provider did not confirm the request. Wait a moment, check your subscriptions, then try again.";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IBillingClaimStore _claims;
    private readonly MaxioOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(MaxioAdvancedBillingClient client,
        IBillingClaimStore claims,
        IOptions<MaxioOptions> options,
        TimeProvider timeProvider,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private static RequestOptions NoRetries => new() { MaxRetries = 0 };

    public static string CustomerReferenceFor(string userName) => $"eshop-{userName.Trim().ToLowerInvariant()}";

    public static string CustomerClaimKey(string customerReference) => $"customer:{Digest(customerReference)}";

    public static string SubscriptionClaimKey(string customerReference, string planHandle) =>
        $"subscription:{Digest(customerReference)}:{planHandle}";

    // Claim keys end up in database error logs, so they must not spell out the shopper's email.
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public Task<PlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        TranslateAsync("list plans", cancellationToken, async () =>
        {
            using var budget = CreateBudget(cancellationToken);
            return await FetchPlansAsync(budget.Token);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default) =>
        TranslateAsync<IReadOnlyList<SubscriptionDto>>("list subscriptions", cancellationToken, async () =>
        {
            using var budget = CreateBudget(cancellationToken);
            var customer = await FindCustomerAsync(CustomerReferenceFor(userName), budget.Token);
            if (customer is null)
            {
                return [];
            }

            var subscriptions = await FetchSubscriptionsAsync(IdOf(customer), budget.Token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).Select(ToDto).ToList();
        });

    public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default) =>
        TranslateAsync("subscribe", cancellationToken, async () =>
        {
            // A create that has been sent must be allowed to finish even if the caller disconnects, so
            // writes are bounded by the budget alone while reads also stop with the request.
            using var writeBudget = new CancellationTokenSource(CallBudget);
            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, writeBudget.Token);
            var calls = new CallTokens(readBudget.Token, writeBudget.Token);

            await EnsurePlanIsOfferedAsync(planHandle, calls.Read);

            var customerReference = CustomerReferenceFor(userName);
            var customerId = await EnsureCustomerAsync(userName.Trim(), customerReference, calls);

            var existing = await FindLiveSubscriptionAsync(customerId, planHandle, calls.Read);
            if (existing is not null)
            {
                return await ExistingAsync(existing, customerId, planHandle, calls.Read);
            }

            return await CreateSubscriptionOnceAsync(customerId, customerReference, planHandle, calls);
        });

    /// <summary>
    /// A double-click can find the first request's subscription while Maxio is still activating it, before
    /// it has a billing date. Give it a moment so both answers confirm the same thing.
    /// </summary>
    private async Task<SubscribeResult> ExistingAsync(Subscription subscription, int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var waitUntil = _timeProvider.GetUtcNow() + ConcurrentWait;
        while (subscription.State == SubscriptionState.Pending && _timeProvider.GetUtcNow() < waitUntil)
        {
            await Task.Delay(ConcurrentPoll, _timeProvider, cancellationToken);
            subscription = await FindLiveSubscriptionAsync(customerId, planHandle, cancellationToken) ?? subscription;
        }

        return new SubscribeResult(ToDto(subscription), Created: false);
    }

    private async Task EnsurePlanIsOfferedAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await FetchPlansAsync(cancellationToken);
        if (catalog.Plans.Any(p => p.Handle == planHandle))
        {
            return;
        }

        throw catalog.IsTruncated
            ? new BillingException(StatusCodes.Status503ServiceUnavailable, "The plan could not be verified.")
            : new BillingException(StatusCodes.Status400BadRequest, "There is no subscription plan with that handle.");
    }

    private async Task<PlanList> FetchPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var isTruncated = true;

        for (var page = 1; page <= MaxPlanPages && isTruncated; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                    Page = page,
                    PerPage = PlansPerPage
                },
                cancellationToken: cancellationToken);

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(ToPlanDto));

            isTruncated = products.Count >= PlansPerPage;
        }

        return new PlanList(plans.OrderBy(p => p.PriceInCents).ToList(), isTruncated);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> FetchSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        return response.Select(r => r.Subscription).OfType<Subscription>().ToList();
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await FetchSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.Id is not null && s.Product?.Handle == planHandle && IsLive(s.State));
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CallTokens calls)
    {
        var existing = await FindCustomerAsync(reference, calls.Read);
        if (existing is not null)
        {
            return IdOf(existing);
        }

        var (claim, createdElsewhere) = await ClaimOrFindAsync(
            key: CustomerClaimKey(reference),
            newReference: () => reference,
            findAtProvider: () => FindCustomerAsync(reference, calls.Read),
            providerId: IdOf,
            calls.Read);

        return claim is null
            ? IdOf(createdElsewhere!)
            : await CreateCustomerAsync(userName, claim, calls);
    }

    private async Task<int> CreateCustomerAsync(string userName, BillingClaim claim, CallTokens calls)
    {
        var at = userName.IndexOf('@');
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    // eShop accounts have no personal name, and Maxio requires one.
                    FirstName = at > 0 ? userName[..at] : userName,
                    LastName = "eShop Customer",
                    Email = userName,
                    Reference = claim.Reference
                }
            }
        };

        try
        {
            var response = await _client.Customers.CreateCustomer(request, NoRetries, calls.Write);
            if (response.Customer.Id is not int id)
            {
                return await SettleCustomerAsync(claim, cause: null);
            }

            await RecordAsync(() => _claims.CompleteAsync(claim.Key, claim.Token, id));
            _logger.LogInformation("Created Maxio customer {CustomerId}", id);
            return id;
        }
        catch (ApiException<CreateCustomerError> ex) when (IsRefusal(ex.StatusCode))
        {
            // A taken reference is also a refusal: someone else may have created this customer.
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity
                && await TryReconcileAsync(ct => FindCustomerAsync(claim.Reference, ct)) is { Id: int id })
            {
                await RecordAsync(() => _claims.CompleteAsync(claim.Key, claim.Token, id));
                return id;
            }

            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw Refused("create customer", ex.StatusCode, ErrorsOf(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex) when (IsRefusal(ex.StatusCode))
        {
            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw Refused("create customer", ex.StatusCode, [], ex);
        }
        catch (AuthSchemeException)
        {
            // Nothing was sent.
            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw;
        }
        catch (Exception ex) when (LeavesOutcomeUnknown(ex))
        {
            return await SettleCustomerAsync(claim, ex);
        }
    }

    private async Task<int> SettleCustomerAsync(BillingClaim claim, Exception? cause)
    {
        _logger.LogWarning(cause, "Creating a Maxio customer had no clear outcome; re-reading it");

        if (await TryReconcileAsync(ct => FindCustomerAsync(claim.Reference, ct)) is { Id: int id })
        {
            await RecordAsync(() => _claims.CompleteAsync(claim.Key, claim.Token, id));
            return id;
        }

        await RecordAsync(() => _claims.MarkUnknownAsync(claim.Key, claim.Token));
        _logger.LogError(cause, "The outcome of a Maxio customer create is unknown");
        throw new BillingException(StatusCodes.Status503ServiceUnavailable, OutcomeUnknownMessage, cause);
    }

    private async Task<SubscribeResult> CreateSubscriptionOnceAsync(int customerId, string customerReference,
        string planHandle, CallTokens calls)
    {
        var (claim, createdElsewhere) = await ClaimOrFindAsync(
            key: SubscriptionClaimKey(customerReference, planHandle),
            newReference: () => $"eshop-sub-{Guid.NewGuid():N}",
            findAtProvider: () => FindLiveSubscriptionAsync(customerId, planHandle, calls.Read),
            providerId: s => s.Id!.Value,
            calls.Read);

        if (claim is null)
        {
            return await ExistingAsync(createdElsewhere!, customerId, planHandle, calls.Read);
        }

        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    Reference = claim.Reference,
                    // No card is captured, so Maxio invoices the customer instead of charging one.
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        };

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(request, NoRetries, calls.Write);
            if (response.Subscription is not { Id: int id } subscription)
            {
                return await SettleSubscriptionAsync(claim, cause: null);
            }

            await RecordAsync(() => _claims.CompleteAsync(claim.Key, claim.Token, id));
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}",
                id, customerId, planHandle);
            return new SubscribeResult(ToDto(subscription), Created: true);
        }
        catch (ApiException<CreateSubscriptionError> ex) when (IsRefusal(ex.StatusCode))
        {
            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw Refused("create subscription", ex.StatusCode, ErrorsOf(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex) when (IsRefusal(ex.StatusCode))
        {
            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw Refused("create subscription", ex.StatusCode, [], ex);
        }
        catch (AuthSchemeException)
        {
            await RecordAsync(() => _claims.ReleaseAsync(claim.Key, claim.Token));
            throw;
        }
        catch (Exception ex) when (LeavesOutcomeUnknown(ex))
        {
            return await SettleSubscriptionAsync(claim, ex);
        }
    }

    private async Task<SubscribeResult> SettleSubscriptionAsync(BillingClaim claim, Exception? cause)
    {
        _logger.LogWarning(cause, "Creating Maxio subscription {Reference} had no clear outcome; re-reading it",
            claim.Reference);

        if (await TryReconcileAsync(ct => FindSubscriptionByReferenceAsync(claim.Reference, ct)) is { Id: int id } found)
        {
            await RecordAsync(() => _claims.CompleteAsync(claim.Key, claim.Token, id));
            return new SubscribeResult(ToDto(found), Created: true);
        }

        await RecordAsync(() => _claims.MarkUnknownAsync(claim.Key, claim.Token));
        _logger.LogError(cause, "The outcome of creating Maxio subscription {Reference} is unknown", claim.Reference);
        throw new BillingException(StatusCodes.Status503ServiceUnavailable, OutcomeUnknownMessage, cause);
    }

    /// <summary>
    /// Either returns a claim the caller now owns (and must act on), or the result another request
    /// already produced.
    /// </summary>
    private async Task<(BillingClaim? Claim, T? Existing)> ClaimOrFindAsync<T>(string key,
        Func<string> newReference,
        Func<Task<T?>> findAtProvider,
        Func<T, int> providerId,
        CancellationToken cancellationToken) where T : class
    {
        var waitUntil = _timeProvider.GetUtcNow() + ConcurrentWait;

        while (true)
        {
            var claim = new BillingClaim(key, newReference(), _timeProvider.GetUtcNow());
            if (await _claims.TryClaimAsync(claim, cancellationToken))
            {
                return (claim, null);
            }

            // Read the claim before asking Maxio: if it says Completed, Maxio already has the result.
            var holder = await _claims.FindAsync(key, cancellationToken);
            if (holder is null)
            {
                continue;
            }

            var existing = await findAtProvider();
            if (existing is not null)
            {
                await RecordAsync(() => _claims.CompleteAsync(key, holder.Token, providerId(existing)));
                return (null, existing);
            }

            var now = _timeProvider.GetUtcNow();
            var abandoned = holder.Status switch
            {
                // Done, but Maxio no longer has it (for example, the subscription was canceled).
                BillingClaimStatus.Completed => true,
                BillingClaimStatus.Unknown => now - holder.UpdatedAt >= UnknownClaimLifetime,
                _ => now - holder.UpdatedAt >= PendingClaimLifetime
            };

            if (abandoned)
            {
                await _claims.ReleaseAsync(key, holder.Token, cancellationToken);
                continue;
            }

            if (holder.Status == BillingClaimStatus.Unknown)
            {
                throw new BillingException(StatusCodes.Status503ServiceUnavailable, OutcomeUnknownMessage);
            }

            if (now >= waitUntil)
            {
                _logger.LogWarning("Refused a duplicate billing request while the first is still running");
                throw new BillingException(StatusCodes.Status409Conflict,
                    "This request is already being processed. Try again in a moment.");
            }

            await Task.Delay(ConcurrentPoll, _timeProvider, cancellationToken);
        }
    }

    /// <summary>Re-reads Maxio on its own budget; a failed re-read means "still unknown".</summary>
    private async Task<T?> TryReconcileAsync<T>(Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var budget = new CancellationTokenSource(ReconcileBudget);
        try
        {
            return await find(budget.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not re-read Maxio to settle an unclear outcome");
            return null;
        }
    }

    /// <summary>
    /// Updates a claim after Maxio has answered. A failure here must not replace that answer; a claim left
    /// behind is settled by the next request.
    /// </summary>
    private async Task RecordAsync(Func<Task> update)
    {
        try
        {
            await update();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not update a billing claim");
        }
    }

    private async Task<T> TranslateAsync<T>(string operation, CancellationToken callerToken, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogError(ex, "Maxio has no product family with the configured handle; check Maxio:ProductFamilyHandle");
            throw new BillingException(StatusCodes.Status502BadGateway, "Subscriptions are not available right now.", ex);
        }
        catch (ApiException ex)
        {
            // Includes ResponseDeserializationException: an answer we could not read.
            _logger.LogError(ex, "Maxio call failed during {Operation} with status {Status}", operation, (int)ex.StatusCode);
            throw ex.StatusCode == HttpStatusCode.TooManyRequests
                ? new BillingException(StatusCodes.Status503ServiceUnavailable, "Billing is busy. Try again shortly.", ex)
                : new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not complete the request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Could not reach Maxio during {Operation}", operation);
            throw new BillingException(StatusCodes.Status502BadGateway, "The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied during {Operation}", operation);
            throw new BillingException(StatusCodes.Status502BadGateway, "Subscriptions are not available right now.", ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio did not answer within the time budget during {Operation}", operation);
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.", ex);
        }
    }

    private BillingException Refused(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception cause)
    {
        _logger.LogWarning("Maxio refused to {Operation} with status {Status}: {Errors}",
            operation, (int)status, string.Join("; ", errors));

        return status switch
        {
            HttpStatusCode.UnprocessableEntity => new BillingException(StatusCodes.Status422UnprocessableEntity,
                errors.Count == 0
                    ? "Billing rejected the request."
                    : $"Billing rejected the request: {string.Join("; ", errors)}",
                cause),
            HttpStatusCode.TooManyRequests => new BillingException(StatusCodes.Status503ServiceUnavailable,
                "Billing is busy. Try again shortly.", cause),
            // Anything else (bad credentials, wrong site) is our fault, not the shopper's.
            _ => new BillingException(StatusCodes.Status502BadGateway,
                "The billing provider could not complete the request.", cause)
        };
    }

    private static IReadOnlyList<string> ErrorsOf(CreateSubscriptionError error) =>
        error.TryGetErrorListResponseModel(out var model) ? model.Errors : [];

    private static IReadOnlyList<string> ErrorsOf(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var model) || model.Errors is not { } errors)
        {
            return [];
        }

        if (errors.TryGetListOfString(out var messages))
        {
            return messages;
        }

        return errors.TryGetCustomerError(out var customerError) && customerError.Customer is { } message
            ? [message]
            : [];
    }

    private static bool IsRefusal(HttpStatusCode status) => (int)status is >= 400 and < 500;

    // A refusal is handled before this is consulted, so any other answer (5xx, unreadable success) and any
    // lost connection or timeout may follow a write that Maxio carried out.
    private static bool LeavesOutcomeUnknown(Exception ex) =>
        ex is ApiException or SdkConnectionException or OperationCanceledException;

    private static CancellationTokenSource CreateBudget(CancellationToken cancellationToken)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CallBudget);
        return budget;
    }

    private static int IdOf(Customer customer) =>
        customer.Id ?? throw new BillingException(StatusCodes.Status502BadGateway,
            "The billing provider returned an incomplete customer.");

    private static bool IsLive(SubscriptionState? state) =>
        state is null
        || !(state == SubscriptionState.Canceled
             || state == SubscriptionState.Expired
             || state == SubscriptionState.FailedToCreate
             || state == SubscriptionState.TrialEnded);

    private static SubscriptionPlanDto ToPlanDto(Product product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Price = (product.PriceInCents ?? 0) / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id ?? 0,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit?.Value,
            State = subscription.State?.Value ?? "unknown",
            NextBillingDate = IsLive(subscription.State)
                ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt
                : null,
            CreatedAt = subscription.CreatedAt
        };
    }

    private readonly record struct CallTokens(CancellationToken Read, CancellationToken Write);
}
