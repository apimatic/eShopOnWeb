using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> on Maxio Advanced Billing, the system of record: the shopper's
/// Maxio customer is found by a reference derived from their user name, their subscriptions are read live.
/// <list type="bullet">
/// <item>Every write is sent once (<see cref="SendOnce"/>); reads keep the SDK's retries.</item>
/// <item>A write whose outcome is unknown (timeout, dropped connection, unreadable 2xx) is settled by one read
/// that looks for what this write would have produced; no match answers "outcome unknown", never a success.</item>
/// <item>Repeated requests (double-clicks) take turns on <see cref="KeyedTurns"/> and are answered with what is
/// already there: one customer per user, one live subscription per user and plan.</item>
/// </list>
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Retries off: a write must never be resent by the SDK (POST on 503, PUT/DELETE on 5xx/timeouts).</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    internal const int PageSize = 200;
    internal const int MaxPages = 10;
    internal const string CustomerReferencePrefix = "eshop-user:";

    /// <summary>Total budget for one public operation (all its Maxio calls together).</summary>
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(45);
    /// <summary>Fresh budget for the read that settles a write whose outcome is unknown.</summary>
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromSeconds(60);
    private const string CancellationMessage = "Canceled by the subscriber via eShopOnWeb.";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly KeyedTurns _turns;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings;
        _turns = turns;
        _cache = cache;
        _logger = logger;
    }

    private string ProductFamilyHandle => _settings.Value.ProductFamilyHandle!.Trim();

    /// <summary>The Maxio customer reference standing for an eShopOnWeb user (user names are unique, case-insensitive).</summary>
    internal static string CustomerReference(string userName) => CustomerReferencePrefix + userName.Trim().ToLowerInvariant();

    // ───────────────────────────── public operations ─────────────────────────────

    public async Task<BillingList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = new Budget(cancellationToken);
        return await GetCatalogAsync(budget.Read);
    }

    public async Task<BillingList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        using var budget = new Budget(cancellationToken);
        var customer = await FindCustomerAsync(CustomerReference(userName), budget.Read);
        if (customer is null)
        {
            return new BillingList<CustomerSubscription>(Array.Empty<CustomerSubscription>(), IsComplete: true);
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id!.Value, budget.Read);
        return new BillingList<CustomerSubscription>(subscriptions.Items.Select(ToDomain).ToList(), subscriptions.IsComplete);
    }

    public async Task<SubscriptionOutcome> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = new Budget(cancellationToken);
        var plan = await RequireOfferedPlanAsync(planHandle, budget.Read);
        var reference = CustomerReference(customer.UserName);

        return await _turns.RunAsync("customer:" + reference, async () =>
        {
            var customerId = await EnsureCustomerAsync(customer, reference, budget);

            // Repeat read: a live subscription to this plan is the answer to a repeated subscribe.
            var existing = await FindLiveSubscriptionOnPlanAsync(customerId, plan.Handle, budget.Read);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe repeated: Maxio customer {CustomerId} already holds subscription {SubscriptionId} on plan {PlanHandle}",
                    customerId, existing.Id, plan.Handle);
                return new SubscriptionOutcome(ToDomain(existing), Changed: false);
            }

            var collectionMethod = await GetCollectionMethodAsync(budget.Read);

            Subscription? created = null;
            try
            {
                var response = await Send("create subscription", token => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // eShopOnWeb captures no payment method: bill by invoice, never by charging a card.
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: token), budget.Write);
                created = response.Subscription;
            }
            catch (SubscriptionBillingException ex) when (IsUnknownOutcome(ex))
            {
                created = await ReconcileAsync(ex, "create subscription",
                    token => FindLiveSubscriptionOnPlanAsync(customerId, plan.Handle, token));
            }

            if (created?.Id is null)
            {
                // A 2xx without a usable subscription: settle it the same way.
                created = await ReconcileAsync(null, "create subscription",
                    token => FindLiveSubscriptionOnPlanAsync(customerId, plan.Handle, token));
            }

            _logger.LogInformation("Subscribed Maxio customer {CustomerId} to plan {PlanHandle}: subscription {SubscriptionId}, state {State}",
                customerId, plan.Handle, created.Id, created.State?.Value);
            return new SubscriptionOutcome(ToDomain(created), Changed: true);
        }, budget.Read);
    }

    public async Task<SubscriptionOutcome> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken cancellationToken)
    {
        using var budget = new Budget(cancellationToken);
        var plan = await RequireOfferedPlanAsync(planHandle, budget.Read);

        return await _turns.RunAsync("subscription:" + subscriptionId, async () =>
        {
            var current = await RequireOwnedSubscriptionAsync(userName, subscriptionId, budget.Read);

            if (IsOnPlan(current, plan.Handle) && IsLive(current))
            {
                return new SubscriptionOutcome(ToDomain(current), Changed: false);
            }

            if (!IsLive(current))
            {
                throw new SubscriptionBillingException(BillingErrorKind.Conflict,
                    $"Subscription {subscriptionId} is '{current.State?.Value ?? "unknown"}'; only an active subscription can switch plans.");
            }

            Subscription? updated;
            try
            {
                var response = await Send("switch plan", token => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            // No ProductChangeDelayed: the product changes now, not at the next renewal.
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: token), budget.Write);
                updated = response.Subscription;
            }
            catch (SubscriptionBillingException ex) when (IsUnknownOutcome(ex))
            {
                updated = await ReconcileAsync(ex, "switch plan",
                    token => ReadSubscriptionOnPlanAsync(subscriptionId, plan.Handle, token));
            }

            if (updated is null || !IsOnPlan(updated, plan.Handle))
            {
                updated = await ReconcileAsync(null, "switch plan",
                    token => ReadSubscriptionOnPlanAsync(subscriptionId, plan.Handle, token));
            }

            _logger.LogInformation("Switched subscription {SubscriptionId} from plan {FromPlan} to plan {ToPlan}",
                subscriptionId, current.Product?.Handle, plan.Handle);
            return new SubscriptionOutcome(ToDomain(updated), Changed: true);
        }, budget.Read);
    }

    public async Task<SubscriptionOutcome> CancelAsync(string userName, int subscriptionId, CancellationToken cancellationToken)
    {
        using var budget = new Budget(cancellationToken);

        return await _turns.RunAsync("subscription:" + subscriptionId, async () =>
        {
            var current = await RequireOwnedSubscriptionAsync(userName, subscriptionId, budget.Read);
            if (IsCanceled(current))
            {
                return new SubscriptionOutcome(ToDomain(current), Changed: false);
            }

            Subscription? canceled;
            try
            {
                var response = await Send("cancel subscription", token => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        // No schedule fields: the cancellation is immediate.
                        Body = new CancellationRequest
                        {
                            Subscription = new CancellationOptions { CancellationMessage = CancellationMessage },
                        },
                    },
                    requestOptions: SendOnce,
                    cancellationToken: token), budget.Write);
                canceled = response.Subscription;
            }
            catch (SubscriptionBillingException ex) when (IsUnknownOutcome(ex) || ex.Kind == BillingErrorKind.Rejected)
            {
                // Unknown outcome, or a refusal such as "already canceled": the subscription already canceled is the answer.
                canceled = await ReconcileAsync(ex, "cancel subscription",
                    token => ReadSubscriptionCanceledAsync(subscriptionId, token));
            }

            if (canceled is null || !IsCanceled(canceled))
            {
                canceled = await ReconcileAsync(null, "cancel subscription",
                    token => ReadSubscriptionCanceledAsync(subscriptionId, token));
            }

            _logger.LogInformation("Canceled subscription {SubscriptionId} (plan {PlanHandle})", subscriptionId, current.Product?.Handle);
            return new SubscriptionOutcome(ToDomain(canceled), Changed: true);
        }, budget.Read);
    }

    // ───────────────────────────── catalog ─────────────────────────────

    private async Task<BillingList<SubscriptionPlan>> GetCatalogAsync(CancellationToken token)
    {
        var cacheKey = "maxio:plans:" + ProductFamilyHandle;
        if (_cache.TryGetValue(cacheKey, out BillingList<SubscriptionPlan>? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var pageNumber = page;
            var items = await Send("list plans", t => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + ProductFamilyHandle,
                    Page = pageNumber,
                    PerPage = PageSize,
                },
                cancellationToken: t), token);

            foreach (var product in items.Select(i => i.Product))
            {
                if (product is null || string.IsNullOrEmpty(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < PageSize)
            {
                complete = true;
                break;
            }
        }

        var result = new BillingList<SubscriptionPlan>(plans, complete);
        if (complete)
        {
            _cache.Set(cacheKey, result, PlanCacheDuration);
        }
        else
        {
            _logger.LogWarning("Plan catalog read stopped at {MaxPages} pages; the result is incomplete", MaxPages);
        }

        return result;
    }

    /// <summary>The plan handle a caller sends must be one this application offers (the configured family's products).</summary>
    private async Task<SubscriptionPlan> RequireOfferedPlanAsync(string? planHandle, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(BillingErrorKind.InvalidRequest, "A plan handle is required.");
        }

        var handle = planHandle.Trim();
        var catalog = await GetCatalogAsync(token);
        var plan = catalog.Items.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (!catalog.IsComplete)
        {
            throw new SubscriptionBillingException(BillingErrorKind.TryAgainLater, "The plan catalog could not be read completely; try again later.");
        }

        throw new SubscriptionBillingException(BillingErrorKind.InvalidRequest, $"'{handle}' is not an offered subscription plan.");
    }

    /// <summary>
    /// The invoice-based collection method this site accepts. eShopOnWeb never captures a payment method, so an
    /// automatic (card) signup charge would be refused ("No payment method was on file"); subscriptions are invoiced
    /// instead: <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy Statements sites.
    /// </summary>
    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken token)
    {
        const string cacheKey = "maxio:collection-method";
        if (_cache.TryGetValue(cacheKey, out CollectionMethod? cached) && cached is not null)
        {
            return cached;
        }

        var site = await Send("read site", t => _client.Sites.ReadSite(cancellationToken: t), token);
        var method = site.Site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _cache.Set(cacheKey, method, TimeSpan.FromHours(1));
        return method;
    }

    // ───────────────────────────── customer ─────────────────────────────

    /// <summary>The caller's Maxio customer, or <c>null</c> when none exists for the reference.</summary>
    private Task<Customer?> FindCustomerAsync(string reference, CancellationToken token) =>
        Send("find customer", async t =>
        {
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t);
                var customer = response.Customer;
                if (customer?.Id is null || !string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable,
                        "The billing provider returned an unexpected customer record.");
                }

                return customer;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, token);

    /// <summary>
    /// One Maxio customer per user: found by reference, created only when absent. Runs inside the caller's turn
    /// on the same reference, so two concurrent requests never both create.
    /// </summary>
    private async Task<int> EnsureCustomerAsync(BillingCustomer user, string reference, Budget budget)
    {
        var existing = await FindCustomerAsync(reference, budget.Read);
        if (existing is not null)
        {
            return existing.Id!.Value;
        }

        try
        {
            var response = await Send("create customer", token => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = FirstNameOf(user),
                            LastName = "eShopOnWeb",
                            Email = user.Email,
                            Reference = reference,
                        },
                    },
                },
                requestOptions: SendOnce,
                cancellationToken: token), budget.Write);

            if (response.Customer?.Id is { } id)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for an eShopOnWeb user", id);
                return id;
            }
        }
        catch (SubscriptionBillingException ex) when (IsUnknownOutcome(ex) || ex.Kind == BillingErrorKind.Rejected)
        {
            // Unknown outcome, or a refusal that may mean the reference is already taken: the customer is the answer.
            var found = await ReconcileAsync(ex, "create customer", token => FindCustomerAsync(reference, token));
            return found.Id!.Value;
        }

        var reconciled = await ReconcileAsync(null, "create customer", token => FindCustomerAsync(reference, token));
        return reconciled.Id!.Value;
    }

    private static string FirstNameOf(BillingCustomer user)
    {
        var at = user.Email.IndexOf('@');
        var local = at > 0 ? user.Email[..at] : user.UserName;
        return string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
    }

    // ───────────────────────────── subscriptions ─────────────────────────────

    /// <summary>All of the customer's subscriptions (page walk, capped at <see cref="MaxPages"/>).</summary>
    private async Task<BillingList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var subscriptions = new List<Subscription>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var pageNumber = page;
            var items = await Send("list subscriptions", t => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = pageNumber, PerPage = PageSize },
                cancellationToken: t), token);

            // Match the owner in code too: another customer's subscription must never reach this caller.
            subscriptions.AddRange(items
                .Select(i => i.Subscription)
                .Where(s => s?.Id is not null && s.Customer?.Id == customerId)
                .Select(s => s!));

            if (items.Count < PageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Subscription list for Maxio customer {CustomerId} stopped at {MaxPages} pages; the result is incomplete",
                customerId, MaxPages);
        }

        return new BillingList<Subscription>(subscriptions, complete);
    }

    /// <summary>The customer's live subscription on <paramref name="planHandle"/>, or <c>null</c>.</summary>
    private async Task<Subscription?> FindLiveSubscriptionOnPlanAsync(int customerId, string planHandle, CancellationToken token)
    {
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, token);
        var match = subscriptions.Items.FirstOrDefault(s => IsLive(s) && IsOnPlan(s, planHandle));
        if (match is null && !subscriptions.IsComplete)
        {
            throw new SubscriptionBillingException(BillingErrorKind.TryAgainLater,
                "Your subscriptions could not be read completely; try again later.");
        }

        return match;
    }

    /// <summary>The <paramref name="subscriptionId"/> a caller sends must be one of their own subscriptions.</summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken token)
    {
        var customer = await FindCustomerAsync(CustomerReference(userName), token);
        if (customer is not null)
        {
            var subscriptions = await ListCustomerSubscriptionsAsync(customer.Id!.Value, token);
            var owned = subscriptions.Items.FirstOrDefault(s => s.Id == subscriptionId);
            if (owned is not null)
            {
                return owned;
            }

            if (!subscriptions.IsComplete)
            {
                throw new SubscriptionBillingException(BillingErrorKind.TryAgainLater,
                    "Your subscriptions could not be read completely; try again later.");
            }
        }

        throw new SubscriptionBillingException(BillingErrorKind.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken token)
    {
        var response = await Send("read subscription", t => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token);
        return response.Subscription ?? throw new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable,
            "The billing provider returned no subscription.");
    }

    private async Task<Subscription?> ReadSubscriptionOnPlanAsync(int subscriptionId, string planHandle, CancellationToken token)
    {
        var subscription = await ReadSubscriptionAsync(subscriptionId, token);
        return IsOnPlan(subscription, planHandle) && IsLive(subscription) ? subscription : null;
    }

    private async Task<Subscription?> ReadSubscriptionCanceledAsync(int subscriptionId, CancellationToken token)
    {
        var subscription = await ReadSubscriptionAsync(subscriptionId, token);
        return IsCanceled(subscription) ? subscription : null;
    }

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static bool IsCanceled(Subscription s) => s.State == SubscriptionState.Canceled;

    private static bool IsOnPlan(Subscription s, string planHandle) =>
        string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal);

    private static CustomerSubscription ToDomain(Subscription s)
    {
        var ended = s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;
        return new CustomerSubscription(
            s.Id!.Value,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.State?.Value ?? "unknown",
            ended ? null : s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    // ───────────────────────────── outcome settlement ─────────────────────────────

    /// <summary>A write that may have taken effect although we got no usable answer.</summary>
    private static bool IsUnknownOutcome(SubscriptionBillingException ex) =>
        ex.InnerException is SdkConnectionException or OperationCanceledException
        || ex.InnerException is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    /// <summary>
    /// Runs the read that proves a write took effect, once, on its own budget. A match is the success. No match:
    /// the original refusal stands; an unknown outcome is reported as such (never as a success, never resent).
    /// </summary>
    private async Task<T> ReconcileAsync<T>(SubscriptionBillingException? original, string operation, Func<CancellationToken, Task<T?>> read)
        where T : class
    {
        using var reconcile = new CancellationTokenSource(ReconcileBudget);
        T? found;
        try
        {
            found = await read(reconcile.Token);
        }
        catch (SubscriptionBillingException readFailure)
        {
            _logger.LogError(readFailure, "Could not confirm the outcome of '{Operation}'", operation);
            found = null;
        }

        if (found is not null)
        {
            if (original is not null)
            {
                _logger.LogWarning("'{Operation}' answered {Kind}, but a follow-up read shows it took effect", operation, original.Kind);
            }

            return found;
        }

        if (original is not null && !IsUnknownOutcome(original))
        {
            throw original;
        }

        _logger.LogError(original, "The outcome of '{Operation}' is unknown: no confirming record was found", operation);
        throw new SubscriptionBillingException(BillingErrorKind.OutcomeUnknown,
            $"The billing provider did not confirm the {operation}. It may or may not have taken effect; check your subscriptions before trying again.",
            innerException: original);
    }

    // ───────────────────────────── the one error ladder ─────────────────────────────

    /// <summary>
    /// Runs one SDK call and converts every SDK failure into a <see cref="SubscriptionBillingException"/> with a
    /// caller-safe message. Typed error bodies are read here, where their concrete type is known.
    /// </summary>
    private async Task<T> Send<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken token)
    {
        try
        {
            return await call(token);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ =>
                {
                    _logger.LogError("Maxio product family configured as Maxio:ProductFamilyHandle was not found ({Status})", (int)ex.StatusCode);
                    return new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable, "The subscription plan catalog is unavailable.", innerException: ex);
                },
                otherwise: raw => FromStatus(operation, ex, ReadRawErrors(raw)));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match(
                onCustomerErrorResponseModel: body => body.Errors is null
                    ? Array.Empty<string>()
                    : body.Errors.Match(
                        onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                        onListOfString: list => list,
                        otherwise: _ => Array.Empty<string>()),
                otherwise: ReadRawErrors));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match(onErrorListResponseModel: body => body.Errors, otherwise: ReadRawErrors));
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match(onErrorListResponseModel: body => body.Errors, otherwise: ReadRawErrors));
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw FromStatus(operation, ex, ex.Error.Match(
                onCancelSubscriptionErrorResponse: body => body.Match(
                    onErrorListResponseModel: list => list.Errors,
                    onSingleErrorResponseModel: single => new[] { single.Error },
                    otherwise: _ => Array.Empty<string>()),
                onNoContent: _ => Array.Empty<string>(),
                otherwise: ReadRawErrors));
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(operation, ex, ReadRawErrors(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio '{Operation}' answered {Status} with a body that could not be read", operation, (int)ex.StatusCode);
                throw new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed.", innerException: ex);
            }

            throw FromStatus(operation, ex, Array.Empty<string>());
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio '{Operation}' did not answer within {Timeout}", operation, ex.Timeout);
            throw new SubscriptionBillingException(BillingErrorKind.Timeout, "The billing provider did not answer in time.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio '{Operation}' could not be reached", operation);
            throw new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable, "The billing provider could not be reached.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied for '{Operation}'", operation);
            throw new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio '{Operation}' was cut off by the operation budget or the caller", operation);
            throw new SubscriptionBillingException(BillingErrorKind.Timeout, "The billing provider did not answer in time.", innerException: ex);
        }
    }

    private SubscriptionBillingException FromStatus(string operation, ApiException ex, IReadOnlyList<string> details)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio '{Operation}' answered {Status}: {Errors}", operation, status, string.Join("; ", details));

        return status switch
        {
            // Our credentials or our quota — not the caller's fault.
            401 or 403 => new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable, "Billing is temporarily unavailable.", innerException: ex),
            429 => new SubscriptionBillingException(BillingErrorKind.TryAgainLater, "Billing is busy; try again shortly.", innerException: ex),
            404 => new SubscriptionBillingException(BillingErrorKind.NotFound, "The requested billing record was not found.", innerException: ex),
            // The provider refused this request — the caller can act on the reasons.
            400 or 409 or 422 => new SubscriptionBillingException(BillingErrorKind.Rejected,
                details.Count > 0 ? string.Join(" ", details) : "The billing provider refused the request.", details, ex),
            _ => new SubscriptionBillingException(BillingErrorKind.ProviderUnavailable, "The billing provider failed to process the request.", innerException: ex),
        };
    }

    /// <summary>Best effort: Maxio error bodies are usually <c>{"errors": [...]}</c>, but a gateway may answer HTML.</summary>
    private static IReadOnlyList<string> ReadRawErrors(RawError raw)
    {
        try
        {
            return raw.ReadAsJson<RawErrorList>()?.Errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList()
                ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private sealed class RawErrorList
    {
        [JsonPropertyName("errors")]
        public List<string>? Errors { get; set; }
    }

    /// <summary>
    /// The total budget of one public operation. Reads also stop when the caller hangs up; writes run on the
    /// budget alone, so a disconnect never cuts a write after Maxio may have acted.
    /// </summary>
    private sealed class Budget : IDisposable
    {
        private readonly CancellationTokenSource _total = new(OperationBudget);
        private readonly CancellationTokenSource _read;

        public Budget(CancellationToken callerAborted)
        {
            _read = CancellationTokenSource.CreateLinkedTokenSource(_total.Token, callerAborted);
        }

        public CancellationToken Read => _read.Token;
        public CancellationToken Write => _total.Token;

        public void Dispose()
        {
            _read.Dispose();
            _total.Dispose();
        }
    }
}
