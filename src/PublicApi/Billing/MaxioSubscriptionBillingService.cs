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
using MaxioCustomer = MaxioAdvancedBilling.Models.Customer;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioSubscriptionState = MaxioAdvancedBilling.Models.Enums.SubscriptionState;
using MaxioCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod;
using Models = MaxioAdvancedBilling.Models;
using Requests = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that talks to Maxio Advanced Billing. Every public member runs under a single call budget
/// and a single exception-translation ladder; every write goes through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Provider maximum page size for both list operations in scope.</summary>
    internal const int PageSize = 200;
    /// <summary>Backstop for page walks that do not depend on the provider signalling the end.</summary>
    internal const int MaxPages = 10;

    /// <summary>Total budget for a read handler; also cut short when the HTTP caller disconnects.</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    /// <summary>Total budget for a write handler; deliberately NOT tied to the caller's disconnect.</summary>
    internal static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    /// <summary>Charge-bearing POSTs are never re-sent by the SDK; Converge owns their recovery.</summary>
    private static readonly RequestOptions NoResend = new() { MaxRetries = 0 };

    private const string CancellationMessage = "Canceled by the shopper in eShopOnWeb.";

    /// <summary>States in which the subscription is still held (it renews or can recover without a new signup).</summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.Ordinal)
    {
        MaxioSubscriptionState.Active.Value,
        MaxioSubscriptionState.Trialing.Value,
        MaxioSubscriptionState.Assessing.Value,
        MaxioSubscriptionState.Pending.Value,
        MaxioSubscriptionState.SoftFailure.Value,
        MaxioSubscriptionState.PastDue.Value,
        MaxioSubscriptionState.AwaitingSignup.Value,
        MaxioSubscriptionState.Paused.Value,
        MaxioSubscriptionState.OnHold.Value,
    };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly Converge _converge;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    // The site's invoicing architecture decides which no-card collection method is legal; it is read once.
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private MaxioCollectionMethod? _invoiceCollectionMethod;

    public MaxioSubscriptionBillingService(MaxioAdvancedBillingClient maxio, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _converge = converge;
        _settings = settings;
        _logger = logger;
    }

    // ------------------------------------------------------------------ public surface

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken requestAborted) =>
        RunAsync(nameof(ListPlansAsync), isWrite: false, requestAborted, ListPlansCoreAsync);

    public Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken requestAborted) =>
        RunAsync(nameof(ListSubscriptionsAsync), isWrite: false, requestAborted, async ct =>
        {
            var customer = await FindCustomerAsync(subscriber.CustomerReference, ct);
            if (customer?.Id is not int customerId)
            {
                return new SubscriptionList(Array.Empty<SubscriptionDto>(), Truncated: false);
            }

            var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
            return new SubscriptionList(subscriptions.Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted) =>
        RunAsync(nameof(SubscribeAsync), isWrite: true, requestAborted, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            var customerId = await EnsureCustomerAsync(subscriber, ct);
            var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);

            var subscription = await _converge.Once(
                $"subscribe:{subscriber.CustomerReference}|{plan.Handle}",
                find: c => FindLiveSubscriptionOnPlanAsync(customerId, plan.Handle, c),
                write: async c =>
                {
                    var response = await _maxio.Subscriptions.CreateSubscription(
                        new Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new Models.CreateSubscriptionRequest
                            {
                                Subscription = new Models.CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customerId,
                                    // No card is captured in this flow: the shopper is invoiced instead of
                                    // charged automatically (a paid signup with automatic collection and no
                                    // payment method is refused by Maxio).
                                    PaymentCollectionMethod = collectionMethod,
                                },
                            },
                        },
                        NoResend, c);
                    // A 2xx without a readable subscription is an unknown outcome: the provider's record decides.
                    var created = response.Subscription ?? await FindLiveSubscriptionOnPlanAsync(customerId, plan.Handle, c)
                        ?? throw SubscriptionBillingException.Unavailable("The subscription outcome could not be confirmed. Please retry.");
                    _logger.LogInformation("Created Maxio subscription {SubscriptionId} on plan {PlanHandle} for customer {CustomerId} (state {State}).",
                        created.Id, plan.Handle, customerId, created.State?.Value);
                    return created;
                },
                ct);

            return ToDto(subscription);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken requestAborted) =>
        RunAsync(nameof(SwitchPlanAsync), isWrite: true, requestAborted, async ct =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            var current = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, ct);

            if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                return ToDto(current); // already on the requested plan: a repeat, answered with the success
            }
            if (!IsLive(current.State))
            {
                throw SubscriptionBillingException.Conflict(
                    $"Subscription {subscriptionId} is {current.State?.Value ?? "not live"} and can no longer change plan.");
            }

            var switched = await _converge.Once(
                $"switch:{subscriptionId}|{plan.Handle}",
                find: c => FindSubscriptionAsync(subscriptionId, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal), c),
                write: async c =>
                {
                    var response = await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
                        new Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new Models.SubscriptionProductMigrationRequest
                            {
                                Migration = new Models.SubscriptionProductMigration
                                {
                                    ProductHandle = plan.Handle,
                                    // Keep the billing period and prorate; false would restart the period today
                                    // and charge the new plan's full price.
                                    PreservePeriod = true,
                                },
                            },
                        },
                        NoResend, c);
                    var migrated = response.Subscription
                        ?? await FindSubscriptionAsync(subscriptionId, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal), c)
                        ?? throw SubscriptionBillingException.Unavailable("The plan change outcome could not be confirmed. Please retry.");
                    _logger.LogInformation("Migrated Maxio subscription {SubscriptionId} from {FromPlan} to {ToPlan}.",
                        subscriptionId, current.Product?.Handle, plan.Handle);
                    return migrated;
                },
                ct);

            return ToDto(switched);
        });

    public Task<SubscriptionDto> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken requestAborted) =>
        RunAsync(nameof(CancelAsync), isWrite: true, requestAborted, async ct =>
        {
            var current = await RequireOwnedSubscriptionAsync(subscriber, subscriptionId, ct);
            if (IsCanceled(current))
            {
                return ToDto(current); // already canceled: a repeat, answered with the success
            }

            var canceled = await _converge.Once(
                $"cancel:{subscriptionId}",
                find: c => FindSubscriptionAsync(subscriptionId, IsCanceled, c),
                write: async c =>
                {
                    // Immediate cancellation: no schedule options are sent.
                    var response = await _maxio.SubscriptionStatus.CancelSubscription(
                        new Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new Models.CancellationRequest
                            {
                                Subscription = new Models.CancellationOptions { CancellationMessage = CancellationMessage },
                            },
                        },
                        cancellationToken: c);
                    var result = response.Subscription
                        ?? await FindSubscriptionAsync(subscriptionId, IsCanceled, c)
                        ?? throw SubscriptionBillingException.Unavailable("The cancellation outcome could not be confirmed. Please retry.");
                    _logger.LogInformation("Canceled Maxio subscription {SubscriptionId} (state {State}).", subscriptionId, result.State?.Value);
                    return result;
                },
                ct);

            return ToDto(canceled);
        });

    // ------------------------------------------------------------------ plans

    private async Task<SubscriptionPlanCatalog> ListPlansCoreAsync(CancellationToken ct)
    {
        var family = "handle:" + _settings.Value.ProductFamilyHandle;
        var plans = new List<SubscriptionPlanDto>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.ProductFamilies.ListProductsForProductFamily(
                new Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = family,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            foreach (var product in batch.Select(r => r?.Product))
            {
                if (product is null || string.IsNullOrEmpty(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }
                plans.Add(ToPlanDto(product));
            }

            if (batch.Count < PageSize)
            {
                return new SubscriptionPlanCatalog(plans, Truncated: false);
            }
        }

        _logger.LogWarning("Plan list for product family {Family} stopped at the {MaxPages}-page cap; result is truncated.", family, MaxPages);
        return new SubscriptionPlanCatalog(plans, Truncated: true);
    }

    /// <summary>A plan handle is accepted only if the configured product family offers it.</summary>
    private async Task<SubscriptionPlanDto> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw SubscriptionBillingException.BadRequest("planHandle is required.");
        }

        var catalog = await ListPlansCoreAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }
        if (catalog.Truncated)
        {
            throw SubscriptionBillingException.Unavailable("The plan catalog could not be read completely; the plan could not be confirmed. Please retry.");
        }
        throw SubscriptionBillingException.BadRequest($"'{planHandle}' is not an available subscription plan.");
    }

    // ------------------------------------------------------------------ site

    /// <summary>
    /// The collection method that bills without a stored payment method: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites (any other value is refused there).
    /// </summary>
    private async Task<MaxioCollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_invoiceCollectionMethod is { } known)
        {
            return known;
        }

        await _siteGate.WaitAsync(ct);
        try
        {
            if (_invoiceCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? MaxioCollectionMethod.Remittance : MaxioCollectionMethod.Invoice;
            _logger.LogInformation("Maxio site uses {Architecture} invoicing; subscriptions are collected by '{CollectionMethod}'.",
                site.RelationshipInvoicingEnabled == true ? "Relationship" : "statement-based", method.Value);
            _invoiceCollectionMethod = method;
            return method;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    // ------------------------------------------------------------------ customers

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _maxio.Customers.ReadCustomerByReference(
                new Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return string.Equals(response.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase)
                ? response.Customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Find-or-create the Maxio customer whose reference stands for this eShop user.</summary>
    private async Task<int> EnsureCustomerAsync(Subscriber subscriber, CancellationToken ct)
    {
        var reference = subscriber.CustomerReference;
        var customer = await _converge.Once(
            $"customer:{reference}",
            find: c => FindCustomerAsync(reference, c),
            write: async c =>
            {
                var (firstName, lastName) = subscriber.DisplayName;
                // CreateCustomer keeps the SDK's default retries: the reference is unique per site, so a
                // re-sent create is refused and Converge finds the customer that landed.
                var response = await _maxio.Customers.CreateCustomer(
                    new Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new Models.CreateCustomerRequest
                        {
                            Customer = new Models.CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = subscriber.Email,
                                Reference = reference,
                            },
                        },
                    },
                    cancellationToken: c);
                _logger.LogInformation("Created Maxio customer {CustomerId} for an eShop user.", response.Customer.Id);
                return response.Customer;
            },
            ct);

        return customer.Id ?? throw new SubscriptionBillingException(502, "The billing provider returned a customer without an id.");
    }

    // ------------------------------------------------------------------ subscriptions

    /// <summary>Walks the customer's subscriptions (every state), re-filtered on the customer id in code.</summary>
    private async Task<(IReadOnlyList<MaxioSubscription> Subscriptions, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var result = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.Subscriptions.ListSubscriptions(
                new Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = PageSize,
                },
                cancellationToken: ct);

            result.AddRange(batch
                .Select(r => r?.Subscription)
                .Where(s => s?.Id is not null && s.Customer?.Id == customerId)
                .Select(s => s!));

            if (batch.Count < PageSize)
            {
                return (result, false);
            }
        }

        _logger.LogWarning("Subscription list for customer {CustomerId} stopped at the {MaxPages}-page cap; result is truncated.", customerId, MaxPages);
        return (result, true);
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionOnPlanAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var (subscriptions, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
        var match = subscriptions
            .Where(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) && IsLive(s.State))
            .OrderBy(s => s.Id)
            .FirstOrDefault();

        if (match is null && truncated)
        {
            // "Not seen in a cut-off list" is not "absent": refuse rather than risk a duplicate subscription.
            throw SubscriptionBillingException.Unavailable("Existing subscriptions could not be read completely. Please retry.");
        }
        return match;
    }

    /// <summary>The subscription must be one of the caller's own: anything else is reported as not found.</summary>
    private async Task<MaxioSubscription> RequireOwnedSubscriptionAsync(Subscriber subscriber, int subscriptionId, CancellationToken ct)
    {
        var notFound = SubscriptionBillingException.NotFound($"Subscription {subscriptionId} was not found.");

        var customer = await FindCustomerAsync(subscriber.CustomerReference, ct);
        if (customer?.Id is not int customerId)
        {
            throw notFound;
        }

        var (subscriptions, _) = await ListCustomerSubscriptionsAsync(customerId, ct);
        return subscriptions.FirstOrDefault(s => s.Id == subscriptionId) ?? throw notFound;
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(int subscriptionId, Func<MaxioSubscription, bool> isDone, CancellationToken ct)
    {
        var response = await _maxio.Subscriptions.ReadSubscription(
            new Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);
        return response.Subscription is { } s && s.Id == subscriptionId && isDone(s) ? s : null;
    }

    private static bool IsLive(MaxioSubscriptionState? state) => state is not null && LiveStates.Contains(state.Value);

    private static bool IsCanceled(MaxioSubscription s) => s.State is not null && s.State == MaxioSubscriptionState.Canceled;

    // ------------------------------------------------------------------ mapping

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name ?? p.Handle!,
        Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(MaxioSubscription s)
    {
        var live = IsLive(s.State);
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value ?? "unknown",
            IsActive = s.State is not null && (s.State == MaxioSubscriptionState.Active || s.State == MaxioSubscriptionState.Trialing),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents) / 100m,
            Currency = s.Currency,
            Interval = s.Product?.Interval,
            IntervalUnit = s.Product?.IntervalUnit?.Value,
            // next_assessment_at is when Maxio next bills (it moves to the retry time after a failed renewal).
            NextBillingAt = live ? s.NextAssessmentAt ?? s.CurrentPeriodEndsAt : null,
            CurrentPeriodStartedAt = s.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            ActivatedAt = s.ActivatedAt,
            CanceledAt = s.CanceledAt,
            CreatedAt = s.CreatedAt,
        };
    }

    // ------------------------------------------------------------------ budget + error boundary

    /// <summary>
    /// Runs one handler under its total budget and translates every SDK failure into
    /// <see cref="SubscriptionBillingException"/>. Reads stop when the caller disconnects; writes run on the
    /// budget alone so a hang-up never cuts a write the provider may already be carrying out.
    /// </summary>
    private async Task<T> RunAsync<T>(string operation, bool isWrite, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var budget = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(isWrite ? WriteBudget : ReadBudget);

        try
        {
            return await body(budget.Token);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            // The configured product family is wrong or gone: our configuration, not the shopper's request.
            var detail = ex.Error.Match(onString: s => s, otherwise: _ => null);
            _logger.LogError(ex, "{Operation}: Maxio refused the plan list for the configured product family ({Status}): {Detail}",
                operation, (int)ex.StatusCode, detail);
            throw new SubscriptionBillingException(502, "The subscription plan catalog is unavailable.", null, ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponseModel: m => m.Errors?.Match(
                    onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                    onListOfString: l => l,
                    otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
                otherwise: _ => Array.Empty<string>());
            throw Provider(operation, ex, errors);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Provider(operation, ex, ex.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>()));
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Provider(operation, ex, ex.Error.Match(onErrorListResponseModel: m => m.Errors, otherwise: _ => Array.Empty<string>()));
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            var errors = ex.Error.Match(
                onCancelSubscriptionErrorResponse: u => u.Match(
                    onErrorListResponseModel: m => m.Errors,
                    onSingleErrorResponseModel: m => new[] { m.Error },
                    otherwise: _ => Array.Empty<string>()),
                onNoContent: _ => Array.Empty<string>(),
                otherwise: _ => Array.Empty<string>());
            throw Provider(operation, ex, errors);
        }
        catch (ApiException<RawError> ex)
        {
            throw Provider(operation, ex, Array.Empty<string>());
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded but its answer is unreadable (unknown outcome).
            // Non-2xx: the provider refused; only the detail was lost — keep the status class.
            _logger.LogError(ex, "{Operation}: unreadable Maxio response ({Status}) for {TargetType}.", operation, (int)ex.StatusCode, ex.TargetType.Name);
            throw (int)ex.StatusCode < 300
                ? new SubscriptionBillingException(502, "The billing provider returned a response that could not be processed. Please retry.", null, ex)
                : Provider(operation, ex, Array.Empty<string>());
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "{Operation}: Maxio did not answer within {Timeout}.", operation, ex.Timeout);
            throw new SubscriptionBillingException(504, "The billing provider did not answer in time. Please retry.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "{Operation}: Maxio unreachable.", operation);
            throw SubscriptionBillingException.Unavailable("The billing provider is unreachable. Please retry.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials are missing or could not be applied.", operation);
            throw new SubscriptionBillingException(502, "The billing provider is unavailable.", null, ex);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && (isWrite || !requestAborted.IsCancellationRequested))
        {
            _logger.LogWarning("{Operation}: exceeded its {Budget} budget.", operation, isWrite ? WriteBudget : ReadBudget);
            throw new SubscriptionBillingException(504, isWrite
                ? "The billing request did not complete in time; it may still take effect. Retrying is safe."
                : "The billing provider did not answer in time. Please retry.", null, ex);
        }
    }

    /// <summary>One mapping from a provider HTTP failure to the caller-facing status, used for every operation.</summary>
    private SubscriptionBillingException Provider(string operation, ApiException ex, IReadOnlyList<string> errors)
    {
        var providerStatus = (int)ex.StatusCode;
        var (status, message) = providerStatus switch
        {
            // Our credentials or our quota: the shopper did nothing wrong and cannot fix it.
            401 or 403 => (502, "The billing provider is unavailable."),
            429 => (503, "The billing provider is busy. Please retry shortly."),
            404 => (404, "The requested billing record was not found."),
            // The provider refused the request itself (validation, state): the shopper can act on the reason.
            >= 400 and < 500 => (422, errors.Count > 0
                ? "The billing provider rejected the request: " + string.Join(" ", errors)
                : "The billing provider rejected the request."),
            _ => (502, "The billing provider failed to process the request. Please retry."),
        };

        if (status >= 500)
            _logger.LogError(ex, "{Operation}: Maxio answered {ProviderStatus}; returning {Status}.", operation, providerStatus, status);
        else
            _logger.LogWarning("{Operation}: Maxio answered {ProviderStatus}: {Errors}", operation, providerStatus, string.Join(" | ", errors));

        return new SubscriptionBillingException(status, message, errors, ex);
    }
}
