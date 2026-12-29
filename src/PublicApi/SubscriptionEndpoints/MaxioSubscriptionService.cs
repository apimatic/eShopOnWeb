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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The only class that talks to Maxio Advanced Billing. Maxio is the system of record: the eShop user is linked to
/// a Maxio customer through the customer's <c>reference</c> (= the caller's user name from the JWT), so nothing
/// is stored locally.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    // Every write passes this: the SDK must never resend a write on its own.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly Turns _turns;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioOptions> options, Turns turns,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _turns = turns;
        _logger = logger;
    }

    private string FamilyHandle => _options.ProductFamilyHandle!;

    // ---------------------------------------------------------------- public operations

    public Task<ListSubscriptionPlansResponse> ListPlansAsync(CancellationToken ct) =>
        Bounded(ReadBudget(ct), async token =>
        {
            var (plans, complete) = await ReadPlansAsync(token);
            return new ListSubscriptionPlansResponse { Plans = plans, IsComplete = complete };
        });

    public Task<ListMySubscriptionsResponse> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Bounded(ReadBudget(ct), async token =>
        {
            var customer = await FindCustomerAsync(userName, token);
            if (customer?.Id is not int customerId)
                return new ListMySubscriptionsResponse();
            var (subs, complete) = await ReadFamilySubscriptionsAsync(customerId, token);
            return new ListMySubscriptionsResponse { Subscriptions = subs.Select(ToDto).ToList(), IsComplete = complete };
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        planHandle = RequirePlanHandle(planHandle);
        // A write runs on the budget alone: a hang-up of the caller must not cut it after Maxio may have acted.
        return Bounded(WriteBudget(), token => _turns.Take("user:" + userName, async () =>
        {
            await RequireOfferedPlanAsync(planHandle, token);
            var customerId = await EnsureCustomerAsync(userName, token);

            var (subs, complete) = await ReadFamilySubscriptionsAsync(customerId, token);
            var live = subs.Where(IsLive).ToList();
            var same = live.FirstOrDefault(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
            if (same != null)
                return ToDto(same); // a repeat: the caller already holds this plan
            if (!complete)
                throw new SubscriptionException(503, "Your subscriptions could not be read completely; please retry.");
            if (live.Count > 0)
                throw new SubscriptionException(409, "You already hold a subscription; switch its plan instead of subscribing again.");

            var created = await Write("create subscription", () => CreateSubscriptionAsync(customerId, planHandle, token),
                async () =>
                {
                    var (after, _) = await ReadFamilySubscriptionsAsync(customerId, token);
                    return after.FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);
                });

            _logger.LogInformation("Subscription {SubscriptionId} created on plan {Plan}", created.Id, planHandle);
            return ToDto(await ConfirmAsync(created, token));
        }, token));
    }

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        planHandle = RequirePlanHandle(planHandle);
        return Bounded(WriteBudget(), token => _turns.Take("sub:" + subscriptionId, async () =>
        {
            var current = await OwnedSubscriptionAsync(userName, subscriptionId, token);
            await RequireOfferedPlanAsync(planHandle, token);
            if (!IsLive(current))
                throw new SubscriptionException(409, "The subscription is no longer active.");
            if (string.Equals(current.Product?.Handle, planHandle, StringComparison.Ordinal))
                return ToDto(current); // already on that plan

            var migrated = await Write("switch plan", async () =>
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, SendOnce, token);
                return response.Subscription;
            }, async () =>
            {
                var read = await ReadSubscriptionAsync(subscriptionId, token);
                return read is { } s && IsLive(s) && s.Product?.Handle == planHandle ? s : null;
            });

            _logger.LogInformation("Subscription {SubscriptionId} switched to {Plan}", subscriptionId, planHandle);
            return ToDto(await ConfirmAsync(migrated, token));
        }, token));
    }

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Bounded(WriteBudget(), token => _turns.Take("sub:" + subscriptionId, async () =>
        {
            var current = await OwnedSubscriptionAsync(userName, subscriptionId, token);
            if (!IsLive(current))
                return ToDto(current); // already canceled: the answer

            var canceled = await Write("cancel subscription", async () =>
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, SendOnce, token);
                return response.Subscription;
            }, async () =>
            {
                var read = await ReadSubscriptionAsync(subscriptionId, token);
                return read is { } s && !IsLive(s) ? s : null;
            });

            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            var final = await ConfirmAsync(canceled, token);
            if (IsLive(final))
                throw new SubscriptionException(502, "The cancellation could not be confirmed.");
            return ToDto(final);
        }, token));

    // ---------------------------------------------------------------- Maxio calls (reads keep client retries)

    private async Task<(List<Product> Plans, bool Complete)> ReadPlansCoreAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + FamilyHandle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                throw Translate(ex, "list plans", writeOutcomeUnknown: false);
            }
            result.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < PerPage)
                return (result, true);
        }
        return (result, false); // cut short by the page cap
    }

    private async Task<(List<SubscriptionPlanDto> Plans, bool Complete)> ReadPlansAsync(CancellationToken ct)
    {
        var (products, complete) = await ReadPlansCoreAsync(ct);
        var plans = products
            .Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name,
                PriceInCents = p.PriceInCents ?? 0,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit?.ToString(),
            }).ToList();
        return (plans, complete);
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var (plans, complete) = await ReadPlansAsync(ct);
        if (plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            return;
        if (!complete)
            throw new SubscriptionException(503, "The plan catalog could not be read completely; please retry.");
        throw new SubscriptionException(400, $"'{planHandle}' is not a plan that is offered.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // unknown reference: no customer yet
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            throw Translate(ex, "read customer", writeOutcomeUnknown: false);
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(userName, ct);
        if (existing?.Id is int id)
            return id;

        var created = await Write("create customer", async () =>
        {
            var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = FirstNameOf(userName),
                        LastName = "eShop User",
                        Email = EmailOf(userName),
                        Reference = userName,
                    },
                },
            }, SendOnce, ct);
            return response.Customer;
        }, () => FindCustomerAsync(userName, ct));

        return created.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_options.PaymentCollectionMethod, out var method) ? method : null,
                },
            },
        }, SendOnce, ct);
        return response.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
    }

    private async Task<(List<Subscription> Subscriptions, bool Complete)> ReadFamilySubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var result = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<SubscriptionResponse> batch;
            try
            {
                batch = await _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = PerPage }, cancellationToken: ct);
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                throw Translate(ex, "list subscriptions", writeOutcomeUnknown: false);
            }
            result.AddRange(batch.Select(b => b.Subscription).Where(s => s != null && InFamily(s))!);
            if (batch.Count < PerPage)
                return (result, true);
        }
        return (result, false);
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            throw Translate(ex, "read subscription", writeOutcomeUnknown: false);
        }
    }

    /// <summary>Ownership gate: the subscription must belong to the caller's customer and the configured family.</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        const string NotFound = "Subscription not found.";
        var customer = await FindCustomerAsync(userName, ct);
        if (customer?.Id is not int customerId)
            throw new SubscriptionException(404, NotFound);
        var (subs, complete) = await ReadFamilySubscriptionsAsync(customerId, ct);
        var match = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (match != null)
            return match;
        if (!complete)
            throw new SubscriptionException(503, "Your subscriptions could not be read completely; please retry.");
        throw new SubscriptionException(404, NotFound);
    }

    /// <summary>Re-reads the subscription once so the caller sees what Maxio holds now, not a transient write response.</summary>
    private async Task<Subscription> ConfirmAsync(Subscription written, CancellationToken ct)
    {
        if (written.Id is not int id)
            return written;
        try { return await ReadSubscriptionAsync(id, ct) ?? written; }
        catch (SubscriptionException) { return written; }
    }

    // ---------------------------------------------------------------- write / reconcile / error mapping

    /// <summary>
    /// Sends a write once. After a dropped connection, a timeout, an unreadable 2xx, or a 422 refusal, one read
    /// shows whether THIS write took effect: a match is the success; no match keeps the error. Any other
    /// answer stands and the write is never sent again.
    /// </summary>
    private async Task<T> Write<T>(string what, Func<Task<T>> send, Func<Task<T?>> proves) where T : class
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            var ambiguous = IsOutcomeUnknown(ex) || (ex is ApiException api && api.StatusCode == HttpStatusCode.UnprocessableEntity);
            if (ambiguous)
            {
                try
                {
                    var found = await proves();
                    if (found != null)
                    {
                        _logger.LogWarning("{What}: write answered {Kind} but the record is there; treating as success", what, ex.GetType().Name);
                        return found;
                    }
                }
                catch (Exception readEx) when (IsProviderFailure(readEx) || readEx is SubscriptionException)
                {
                    _logger.LogWarning(readEx, "{What}: reconciling read failed", what);
                }
            }
            throw Translate(ex, what, writeOutcomeUnknown: true);
        }
    }

    private static bool IsProviderFailure(Exception ex) =>
        ex is SdkException; // ApiException, ResponseDeserializationException, SdkConnectionException/Timeout, AuthSchemeException

    private static bool IsOutcomeUnknown(Exception ex) => ex switch
    {
        SdkConnectionException => true, // includes SdkTimeoutException
        ResponseDeserializationException d => (int)d.StatusCode is >= 200 and < 300,
        _ => false,
    };

    private SubscriptionException Translate(Exception ex, string what, bool writeOutcomeUnknown)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio {What}: timeout", what);
                return new SubscriptionException(504, writeOutcomeUnknown
                    ? "Maxio did not answer in time; the outcome is unknown."
                    : "Maxio did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio {What}: connection failure", what);
                return new SubscriptionException(502, writeOutcomeUnknown
                    ? "Maxio could not be reached; the outcome is unknown."
                    : "Maxio could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio {What}: credentials missing or not applicable", what);
                return new SubscriptionException(502, "The billing system is unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status is >= 200 and < 300)
                {
                    _logger.LogError(ex, "Maxio {What}: unreadable 2xx response", what);
                    return new SubscriptionException(502, "The billing system returned a response that could not be processed; the outcome is unknown.", ex);
                }
                if (status is 401 or 403)
                {
                    _logger.LogError(ex, "Maxio {What}: our credentials were refused ({Status})", what, status);
                    return new SubscriptionException(502, "The billing system is unavailable.", ex);
                }
                if (status == 429)
                {
                    _logger.LogWarning(ex, "Maxio {What}: rate limited", what);
                    return new SubscriptionException(503, "The billing system is busy; please retry.", ex);
                }
                if (status is >= 400 and < 500)
                {
                    var detail = ErrorDetail(ex);
                    _logger.LogWarning(ex, "Maxio {What}: refused with {Status}: {Detail}", what, status, detail);
                    return new SubscriptionException(status,
                        $"The billing system refused the request ({what}, HTTP {status})." + (detail is null ? "" : " " + detail), ex);
                }
                _logger.LogError(ex, "Maxio {What}: provider error {Status}", what, status);
                return new SubscriptionException(502, "The billing system failed to process the request.", ex);
            default:
                _logger.LogError(ex, "Maxio {What}: unexpected failure", what);
                return new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }

    /// <summary>The validation messages Maxio gave for a refused write (they describe the caller's request, not our internals).</summary>
    private static string? ErrorDetail(Exception ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> a: a.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MigrateSubscriptionProductError> m: m.Error.TryGetErrorListResponseModel(out list); break;
        }
        return list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : null;
    }

    // One home for the total budget of a call.
    private static async Task<T> Bounded<T>(CancellationTokenSource cts, Func<CancellationToken, Task<T>> call)
    {
        using (cts)
        {
            try { return await call(cts.Token); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new SubscriptionException(504, "The request took too long.");
            }
        }
    }

    private static CancellationTokenSource ReadBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static CancellationTokenSource WriteBudget() => new(Budget);

    // ---------------------------------------------------------------- helpers

    private static string RequirePlanHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle)
            ? throw new SubscriptionException(400, "planHandle is required.")
            : handle.Trim();

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, FamilyHandle, StringComparison.Ordinal);

    private static bool IsLive(Subscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private static string EmailOf(string userName) => userName.Contains('@') ? userName : userName + "@eshop.invalid";

    private static string FirstNameOf(string userName)
    {
        var at = userName.IndexOf('@');
        var local = at > 0 ? userName[..at] : userName;
        return string.IsNullOrWhiteSpace(local) ? "eShop" : local;
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        State = s.State?.ToString(),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
