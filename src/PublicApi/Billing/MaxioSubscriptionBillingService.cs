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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Models = MaxioAdvancedBilling.Models;
using Enums = MaxioAdvancedBilling.Models.Enums;
using CustomerRequests = MaxioAdvancedBilling.Requests.Customers;
using FamilyRequests = MaxioAdvancedBilling.Requests.ProductFamilies;
using StatusRequests = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using SubscriptionRequests = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Recurring-subscription billing for eShopOnWeb shoppers. Maxio is the system of record.</summary>
public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken requestAborted);
    Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(string userName, CancellationToken requestAborted);
    Task<SubscriptionSummary> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken requestAborted);
    Task<SubscriptionSummary> CancelAsync(string userName, int subscriptionId, CancellationToken requestAborted);
}

/// <summary>
/// Maxio Advanced Billing implementation. Rules it keeps (see maxio-advanced-billing-plan.md):
/// <list type="bullet">
/// <item>Every write is sent once (<see cref="SendOnce"/>); reads keep the SDK's retries.</item>
/// <item>Every request's Maxio work runs under one budget; writes are not cut by the caller hanging up.</item>
/// <item>Subscribe / customer-create / switch / cancel are repeats: a read answers a repeat, and a read settles a
/// write whose outcome is unknown. When it cannot, the caller gets "outcome unknown", never a success.</item>
/// <item>Plan handles must be in the configured family's plan list; subscription ids must be the caller's.</item>
/// </list>
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Retries off: a write goes to Maxio exactly once; an ambiguous result is settled by a read.</summary>
    internal static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    public const int PlanPageSize = 200; // the API's maximum per_page
    public const int PlanPageCap = 10;

    /// <summary>States in which the shopper still holds the subscription (live or in a payment problem).</summary>
    private static readonly Enums.SubscriptionState[] HeldStates =
    {
        Enums.SubscriptionState.Active,
        Enums.SubscriptionState.Trialing,
        Enums.SubscriptionState.Assessing,
        Enums.SubscriptionState.Pending,
        Enums.SubscriptionState.Paused,
        Enums.SubscriptionState.PastDue,
        Enums.SubscriptionState.SoftFailure,
        Enums.SubscriptionState.Unpaid,
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly IBillingCustomerDirectory _directory;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        IBillingCustomerDirectory directory,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _directory = directory;
        _logger = logger;
    }

    // ------------------------------------------------------------------ public operations

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted)
    {
        using var budget = new Budget(_settings.RequestBudget, requestAborted);
        return await Guard(budget, () => LoadCatalogAsync(budget));
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken requestAborted)
    {
        var handle = RequirePlanHandle(planHandle);
        using var budget = new Budget(_settings.RequestBudget, requestAborted);
        return await Guard(budget, async () =>
        {
            // Validate the plan before anything is created (no stray customer for a bad handle).
            await RequireOfferedPlanAsync(handle, budget);

            // One subscribe per user at a time: a double-click waits for the first and is answered by it.
            return await _turns.Take("user:" + userName, async () =>
            {
                var customerId = await EnsureCustomerAsync(userName, budget);

                var held = FindHeld(await ListCustomerSubscriptionsAsync(customerId, budget.Read), handle);
                if (held is not null)
                {
                    _logger.LogInformation("Subscribe repeat: customer {CustomerId} already holds subscription {SubscriptionId} on plan {PlanHandle}",
                        customerId, held.Id, handle);
                    return new SubscribeResult(ToSummary(held), Created: false);
                }

                var created = await CreateSubscriptionAsync(customerId, handle, budget);
                return new SubscribeResult(ToSummary(created), Created: true);
            }, budget.Read);
        });
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(string userName, CancellationToken requestAborted)
    {
        using var budget = new Budget(_settings.RequestBudget, requestAborted);
        return await Guard(budget, async () =>
        {
            var customer = await ReadCustomerByReferenceAsync(userName, budget.Read);
            if (customer?.Id is not int customerId)
                return (IReadOnlyList<SubscriptionSummary>)Array.Empty<SubscriptionSummary>();

            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, budget.Read);
            return subscriptions.Select(ToSummary).OrderByDescending(s => s.Id).ToList();
        });
    }

    public async Task<SubscriptionSummary> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken requestAborted)
    {
        var handle = RequirePlanHandle(planHandle);
        using var budget = new Budget(_settings.RequestBudget, requestAborted);
        return await Guard(budget, async () =>
        {
            await RequireOwnedSubscriptionAsync(userName, subscriptionId, budget);
            await RequireOfferedPlanAsync(handle, budget);

            return await _turns.Take("subscription:" + subscriptionId, async () =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId, budget.Read);
                if (IsOnPlan(current, handle))
                {
                    _logger.LogInformation("Switch repeat: subscription {SubscriptionId} is already on plan {PlanHandle}", subscriptionId, handle);
                    return ToSummary(current);
                }

                if (!IsHeld(current))
                    throw new BillingException(BillingFailure.Rejected,
                        $"Subscription {subscriptionId} is {current.State?.Value ?? "not active"}; only an active subscription can switch plans.");

                var updated = await UpdateProductAsync(subscriptionId, handle, budget);
                return ToSummary(updated);
            }, budget.Read);
        });
    }

    public async Task<SubscriptionSummary> CancelAsync(string userName, int subscriptionId, CancellationToken requestAborted)
    {
        using var budget = new Budget(_settings.RequestBudget, requestAborted);
        return await Guard(budget, async () =>
        {
            await RequireOwnedSubscriptionAsync(userName, subscriptionId, budget);

            return await _turns.Take("subscription:" + subscriptionId, async () =>
            {
                var current = await ReadSubscriptionAsync(subscriptionId, budget.Read);
                if (current.State == Enums.SubscriptionState.Canceled)
                {
                    _logger.LogInformation("Cancel repeat: subscription {SubscriptionId} is already canceled", subscriptionId);
                    return ToSummary(current);
                }

                var canceled = await CancelSubscriptionAsync(subscriptionId, budget);
                return ToSummary(canceled);
            }, budget.Read);
        });
    }

    // ------------------------------------------------------------------ invariants

    private static string RequirePlanHandle(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle is required.");
        return planHandle.Trim();
    }

    /// <summary>The handle must be one the configured family's plan list returns.</summary>
    private async Task RequireOfferedPlanAsync(string handle, Budget budget)
    {
        var catalog = await LoadCatalogAsync(budget);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            return;

        if (catalog.IsTruncated)
            throw new BillingException(BillingFailure.ProviderUnavailable,
                "The plan list is too long to verify the requested plan right now.");

        throw new BillingException(BillingFailure.InvalidRequest, $"'{handle}' is not an available subscription plan.");
    }

    /// <summary>The subscription id must be one of the caller's own subscriptions; anything else is a 404.</summary>
    private async Task RequireOwnedSubscriptionAsync(string userName, int subscriptionId, Budget budget)
    {
        var customer = await ReadCustomerByReferenceAsync(userName, budget.Read);
        if (customer?.Id is int customerId)
        {
            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, budget.Read);
            if (subscriptions.Any(s => s.Id == subscriptionId))
                return;
        }

        throw new BillingException(BillingFailure.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    // ------------------------------------------------------------------ plan catalogue (paged read)

    private async Task<PlanCatalog> LoadCatalogAsync(Budget budget)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            IReadOnlyList<Models.ProductResponse> items;
            try
            {
                items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new FamilyRequests.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PlanPageSize,
                    },
                    cancellationToken: budget.Read);
            }
            catch (ApiException<ListProductsForProductFamilyError> ex)
            {
                // A 404 here means the configured family does not exist: our configuration, not the caller's fault.
                var detail = ex.Error.Match<string?>(onString: s => s, otherwise: _ => null);
                _logger.LogError("Maxio plan list failed with {Status} for the configured product family: {Detail}", (int)ex.StatusCode, detail);
                throw new BillingException(BillingFailure.ProviderUnavailable, "Subscription plans are unavailable right now.", ex.StatusCode, ex);
            }

            foreach (var product in items.Select(i => i.Product))
            {
                if (string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                    continue;
                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name,
                    product.Description,
                    product.PriceInCents is long cents ? cents / 100m : null,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PlanPageSize)
                break; // short or empty page: the end of the list

            if (page >= PlanPageCap)
            {
                truncated = true;
                _logger.LogWarning("Maxio plan list hit the page cap ({PageCap} pages of {PageSize}); returning a truncated list", PlanPageCap, PlanPageSize);
                break;
            }
        }

        return new PlanCatalog(plans, truncated);
    }

    // ------------------------------------------------------------------ customers

    private async Task<Models.Customer?> ReadCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new CustomerRequests.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer with that reference yet
        }
    }

    /// <summary>
    /// REPEATS row "CreateCustomer": a customer with reference = user name is the answer. Read first; create once;
    /// after a refusal saying the reference exists, or an ambiguous result, read once more.
    /// Runs under the caller's per-user turn.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(string userName, Budget budget)
    {
        var existing = await ReadCustomerByReferenceAsync(userName, budget.Read);
        if (existing?.Id is int existingId)
            return existingId;

        var profile = await _directory.GetProfileAsync(userName);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CustomerRequests.CreateCustomerOperationRequest
                {
                    Body = new Models.CreateCustomerRequest
                    {
                        Customer = new Models.CreateCustomer
                        {
                            FirstName = profile.FirstName,
                            LastName = profile.LastName,
                            Email = profile.Email,
                            Reference = userName,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: budget.Write);

            if (created.Customer.Id is int createdId)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId}", createdId);
                return createdId;
            }

            return await ReconcileCustomerAsync(userName, null, "the create response carried no customer id");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var messages = ex.Error.Match(
                onCustomerErrorResponseModel: m => m.Errors?.Match(
                    onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                    onListOfString: l => l.ToArray(),
                    otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
                otherwise: _ => Array.Empty<string>());

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Possibly "reference already taken" by a concurrent request on another instance: the read decides.
                var raced = await ReadAfterAmbiguousWrite("CreateCustomer", ct => ReadCustomerByReferenceAsync(userName, ct));
                if (raced?.Id is int racedId)
                    return racedId;
            }

            throw FromProviderAnswer("CreateCustomer", ex.StatusCode, messages, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, budget))
        {
            return await ReconcileCustomerAsync(userName, ex, "the create call did not complete");
        }
    }

    private async Task<int> ReconcileCustomerAsync(string userName, Exception? cause, string why)
    {
        var customer = await ReadAfterAmbiguousWrite("CreateCustomer", ct => ReadCustomerByReferenceAsync(userName, ct));
        if (customer?.Id is int id)
        {
            _logger.LogInformation("CreateCustomer reconciled: customer {CustomerId} exists after {Why}", id, why);
            return id;
        }

        throw OutcomeUnknown("CreateCustomer", why, cause);
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<IReadOnlyList<Models.Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var responses = await _client.Customers.ListCustomerSubscriptions(
            new CustomerRequests.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return responses.Select(r => r.Subscription).OfType<Models.Subscription>().ToList();
    }

    private async Task<Models.Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new SubscriptionRequests.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);
            return response.Subscription
                   ?? throw new BillingException(BillingFailure.ProviderUnavailable, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(BillingFailure.NotFound, $"Subscription {subscriptionId} was not found.", ex.StatusCode, ex);
        }
    }

    /// <summary>REPEATS row "CreateSubscription": read-first ran in the caller; this sends the create once and settles an ambiguous result.</summary>
    private async Task<Models.Subscription> CreateSubscriptionAsync(int customerId, string handle, Budget budget)
    {
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new SubscriptionRequests.CreateSubscriptionOperationRequest
                {
                    Body = new Models.CreateSubscriptionRequest
                    {
                        Subscription = new Models.CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            // eShopOnWeb has no card-capture flow, so no payment method is ever on file. With the
                            // site default (automatic) Maxio refuses a paid signup ("No payment method was on file").
                            // Remittance bills by invoice instead of charging a card (createSubscription.40).
                            PaymentCollectionMethod = Enums.CollectionMethod.Remittance,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: budget.Write);

            if (response.Subscription?.Id is not null)
            {
                _logger.LogInformation("Created subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle} in state {State}",
                    response.Subscription.Id, customerId, handle, response.Subscription.State?.Value);
                return response.Subscription;
            }

            return await ReconcileSubscriptionCreateAsync(customerId, handle, null, "the create response carried no subscription");
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var messages = ex.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>());
            throw FromProviderAnswer("CreateSubscription", ex.StatusCode, messages, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, budget))
        {
            return await ReconcileSubscriptionCreateAsync(customerId, handle, ex, "the create call did not complete");
        }
    }

    private async Task<Models.Subscription> ReconcileSubscriptionCreateAsync(int customerId, string handle, Exception? cause, string why)
    {
        // The read-first found no held subscription on this plan, so one found now is this write's.
        var found = await ReadAfterAmbiguousWrite("CreateSubscription",
            async ct => FindHeld(await ListCustomerSubscriptionsAsync(customerId, ct), handle));
        if (found is not null)
        {
            _logger.LogInformation("CreateSubscription reconciled: subscription {SubscriptionId} exists after {Why}", found.Id, why);
            return found;
        }

        throw OutcomeUnknown("CreateSubscription", why, cause);
    }

    /// <summary>REPEATS row "UpdateSubscription": switch the product immediately (not a delayed change, not a migration).</summary>
    private async Task<Models.Subscription> UpdateProductAsync(int subscriptionId, string handle, Budget budget)
    {
        try
        {
            var response = await _client.Subscriptions.UpdateSubscription(
                new SubscriptionRequests.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new Models.UpdateSubscriptionRequest
                    {
                        Subscription = new Models.UpdateSubscription { ProductHandle = handle },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: budget.Write);

            if (response.Subscription is { } updated)
            {
                _logger.LogInformation("Switched subscription {SubscriptionId} to plan {PlanHandle}", subscriptionId, handle);
                return updated;
            }

            return await ReconcileSwitchAsync(subscriptionId, handle, null, "the update response carried no subscription");
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            var messages = ex.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>());
            throw FromProviderAnswer("UpdateSubscription", ex.StatusCode, messages, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, budget))
        {
            return await ReconcileSwitchAsync(subscriptionId, handle, ex, "the update call did not complete");
        }
    }

    private async Task<Models.Subscription> ReconcileSwitchAsync(int subscriptionId, string handle, Exception? cause, string why)
    {
        var current = await ReadAfterAmbiguousWrite("UpdateSubscription", ct => ReadSubscriptionOrNullAsync(subscriptionId, ct));
        if (current is not null && IsOnPlan(current, handle))
        {
            _logger.LogInformation("UpdateSubscription reconciled: subscription {SubscriptionId} is on plan {PlanHandle} after {Why}", subscriptionId, handle, why);
            return current;
        }

        throw OutcomeUnknown("UpdateSubscription", why, cause);
    }

    /// <summary>REPEATS row "CancelSubscription": cancel immediately; "already canceled" is the success.</summary>
    private async Task<Models.Subscription> CancelSubscriptionAsync(int subscriptionId, Budget budget)
    {
        try
        {
            var response = await _client.SubscriptionStatus.CancelSubscription(
                new StatusRequests.CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new Models.CancellationRequest
                    {
                        Subscription = new Models.CancellationOptions
                        {
                            CancellationMessage = "Canceled by the subscriber from eShopOnWeb.",
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: budget.Write);

            if (response.Subscription is { } canceled)
            {
                _logger.LogInformation("Canceled subscription {SubscriptionId}; state {State}", subscriptionId, canceled.State?.Value);
                return canceled;
            }

            return await ReconcileCancelAsync(subscriptionId, null, "the cancel response carried no subscription");
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            var messages = ex.Error.Match(
                onCancelSubscriptionErrorResponse: body => body.Match(
                    onErrorListResponseModel: l => l.Errors,
                    onSingleErrorResponseModel: s => new[] { s.Error },
                    otherwise: _ => Array.Empty<string>()),
                onNoContent: _ => Array.Empty<string>(),
                otherwise: _ => Array.Empty<string>());

            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // "Already canceled" (e.g. a concurrent cancel elsewhere) is the success this write wants.
                var current = await ReadAfterAmbiguousWrite("CancelSubscription", ct => ReadSubscriptionOrNullAsync(subscriptionId, ct));
                if (current?.State == Enums.SubscriptionState.Canceled)
                    return current;
            }

            throw FromProviderAnswer("CancelSubscription", ex.StatusCode, messages, ex);
        }
        catch (Exception ex) when (IsAmbiguous(ex, budget))
        {
            return await ReconcileCancelAsync(subscriptionId, ex, "the cancel call did not complete");
        }
    }

    private async Task<Models.Subscription> ReconcileCancelAsync(int subscriptionId, Exception? cause, string why)
    {
        var current = await ReadAfterAmbiguousWrite("CancelSubscription", ct => ReadSubscriptionOrNullAsync(subscriptionId, ct));
        if (current?.State == Enums.SubscriptionState.Canceled)
        {
            _logger.LogInformation("CancelSubscription reconciled: subscription {SubscriptionId} is canceled after {Why}", subscriptionId, why);
            return current;
        }

        throw OutcomeUnknown("CancelSubscription", why, cause);
    }

    private async Task<Models.Subscription?> ReadSubscriptionOrNullAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return await ReadSubscriptionAsync(subscriptionId, ct);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ mapping

    private static bool IsHeld(Models.Subscription subscription) =>
        subscription.State is { } state && HeldStates.Any(held => held == state);

    private static bool IsOnPlan(Models.Subscription subscription, string handle) =>
        string.Equals(subscription.Product?.Handle, handle, StringComparison.Ordinal);

    private static Models.Subscription? FindHeld(IEnumerable<Models.Subscription> subscriptions, string handle) =>
        subscriptions.Where(s => s.Id is not null && IsHeld(s) && IsOnPlan(s, handle))
            .OrderByDescending(s => s.Id)
            .FirstOrDefault();

    internal static SubscriptionSummary ToSummary(Models.Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents;
        return new SubscriptionSummary(
            Id: s.Id ?? 0,
            State: s.State?.Value,
            IsActive: IsHeld(s),
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            Price: cents is long c ? c / 100m : null,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            // next_assessment_at is when Maxio next attempts to bill; fall back to the period end.
            NextBillingAt: IsHeld(s) ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CanceledAt: s.CanceledAt,
            CancelAtEndOfPeriod: s.CancelAtEndOfPeriod);
    }

    // ------------------------------------------------------------------ error boundary

    /// <summary>
    /// The one place SDK failures become <see cref="BillingException"/>s. Typed (Case A) bodies are read at
    /// each write's own catch; this handles everything else the SDK can raise.
    /// </summary>
    private async Task<T> Guard<T>(Budget budget, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (budget.CallerHungUp)
        {
            throw; // the caller is gone; not a provider failure
        }
        catch (OperationCanceledException ex) when (budget.Expired)
        {
            _logger.LogError("Maxio did not answer within the {Budget} request budget", _settings.RequestBudget);
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing system did not answer in time.", null, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderAnswer("Maxio read", ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Maxio returned a body that could not be read as {TargetType} (HTTP {Status})", ex.TargetType.Name, (int)ex.StatusCode);
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing system returned a response that could not be processed.", ex.StatusCode, ex);
        }
        catch (ApiException ex)
        {
            throw FromProviderAnswer("Maxio call", ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Maxio did not answer within {Timeout}", ex.Timeout);
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing system did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex.InnerException, "Maxio could not be reached");
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing system could not be reached.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogCritical(ex.InnerException, "Maxio credentials are missing or could not be applied");
            throw new BillingException(BillingFailure.ProviderUnavailable, "The billing system is not available.", null, ex);
        }
    }

    private BillingException FromProviderAnswer(string operation, HttpStatusCode status, IReadOnlyList<string> messages, Exception cause)
    {
        var detail = messages.Count > 0 ? string.Join(" ", messages) : null;
        var code = (int)status;

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogCritical("{Operation}: Maxio refused our credentials (HTTP {Status})", operation, code);
            return new BillingException(BillingFailure.ProviderUnavailable, "The billing system is not available.", status, cause);
        }

        if (status == HttpStatusCode.TooManyRequests || code >= 500)
        {
            _logger.LogError("{Operation}: Maxio answered HTTP {Status}", operation, code);
            return new BillingException(BillingFailure.ProviderUnavailable, "The billing system is temporarily unavailable.", status, cause);
        }

        _logger.LogWarning("{Operation}: Maxio rejected the request with HTTP {Status}: {Detail}", operation, code, detail);
        return status == HttpStatusCode.NotFound
            ? new BillingException(BillingFailure.NotFound, detail ?? "Not found.", status, cause)
            : new BillingException(BillingFailure.Rejected, detail ?? "The billing system rejected the request.", status, cause);
    }

    private BillingException OutcomeUnknown(string operation, string why, Exception? cause)
    {
        _logger.LogError(cause, "{Operation}: outcome unknown ({Why}) and the follow-up read found no result", operation, why);
        return new BillingException(BillingFailure.OutcomeUnknown,
            "The billing system did not confirm the change. Check GET /api/my-subscriptions before trying again.", null, cause);
    }

    /// <summary>A write whose result we could not see: the connection dropped, it timed out, or the success body was unreadable.</summary>
    private static bool IsAmbiguous(Exception ex, Budget budget) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException d => (int)d.StatusCode is >= 200 and < 300,
        OperationCanceledException => budget.WriteCanceled,
        _ => false,
    };

    /// <summary>The settling read gets a fresh budget of its own, so a spent request budget does not skip it.</summary>
    private async Task<T?> ReadAfterAmbiguousWrite<T>(string operation, Func<CancellationToken, Task<T?>> read) where T : class
    {
        using var fresh = new CancellationTokenSource(_settings.ReconciliationBudget);
        try
        {
            return await read(fresh.Token);
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or BillingException)
        {
            _logger.LogError(ex, "{Operation}: the read that settles an ambiguous write failed", operation);
            return null;
        }
    }

    /// <summary>
    /// One total budget per PublicApi request. Reads stop when the caller hangs up or the budget runs out; writes
    /// run on the budget alone, so a hang-up never cuts a write after Maxio may have acted.
    /// </summary>
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _total;
        private readonly CancellationTokenSource _reads;
        private readonly CancellationToken _callerAborted;

        public Budget(TimeSpan total, CancellationToken callerAborted)
        {
            _callerAborted = callerAborted;
            _total = new CancellationTokenSource(total);
            _reads = CancellationTokenSource.CreateLinkedTokenSource(_total.Token, callerAborted);
        }

        public CancellationToken Read => _reads.Token;
        public CancellationToken Write => _total.Token;
        public bool Expired => _total.IsCancellationRequested;
        public bool WriteCanceled => _total.IsCancellationRequested;
        public bool CallerHungUp => _callerAborted.IsCancellationRequested && !_total.IsCancellationRequested;

        public void Dispose()
        {
            _reads.Dispose();
            _total.Dispose();
        }
    }
}
