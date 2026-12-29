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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionView>> ListMineAsync(string userName, CancellationToken ct);
    Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// Fronts the Maxio SDK. Every public member goes through <see cref="Run{T}"/>: one budget for the whole
/// call and one SDK-failure -> <see cref="SubscriptionException"/> translation ladder.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Run(write: false, ct, c => LoadPlansAsync(c));

    public Task<IReadOnlyList<SubscriptionView>> ListMineAsync(string userName, CancellationToken ct) =>
        Run<IReadOnlyList<SubscriptionView>>(write: false, ct, async c =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userName), c);
            if (customer?.Id is not int id) return Array.Empty<SubscriptionView>();
            var subs = await ListSubscriptionsAsync(id, c);
            return subs.Select(ToView).ToList();
        });

    public Task<SubscriptionView> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Run(write: true, ct, async c =>
        {
            var handle = (planHandle ?? _settings.DefaultPlanHandle)?.Trim();
            if (string.IsNullOrEmpty(handle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");

            await RequirePlanAsync(handle, c);

            var userRef = CustomerReference(userName);
            var customerId = await EnsureCustomerAsync(userName, userRef, c);

            var sub = await _converge.Once<Subscription>($"sub:{userRef}:{handle}",
                find: async f => (await ListSubscriptionsAsync(customerId, f))
                    .FirstOrDefault(s => s.Product?.Handle == handle && IsLive(s)),
                write: async w =>
                {
                    var resp = await _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    Reference = $"eshop-sub:{userRef}:{handle}",
                                    PaymentCollectionMethod = CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var pcm) ? pcm : null,
                                },
                            },
                        }, NoRetry, w);
                    return resp.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
                }, c);

            _logger.LogInformation("Subscription {SubscriptionId} on plan {Plan} for {UserRef}", sub.Id, handle, userRef);
            return ToView(sub);
        });

    public Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(write: true, ct, async c =>
        {
            var handle = planHandle?.Trim();
            if (string.IsNullOrEmpty(handle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");

            var userRef = CustomerReference(userName);
            var current = await RequireOwnedAsync(userRef, subscriptionId, c);
            await RequirePlanAsync(handle, c);
            if (!IsLive(current))
                throw new SubscriptionException(SubscriptionFailure.Conflict, "Subscription is not active.");

            var sub = await _converge.Once<Subscription>($"switch:{subscriptionId}:{handle}",
                find: async f =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, f);
                    return s is not null && s.Product?.Handle == handle && IsLive(s) ? s : null;
                },
                write: async w =>
                {
                    var resp = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle },
                            },
                        }, NoRetry, w);
                    return resp.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
                }, c);

            return ToView(sub);
        });

    public Task<SubscriptionView> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(write: true, ct, async c =>
        {
            await RequireOwnedAsync(CustomerReference(userName), subscriptionId, c);

            var sub = await _converge.Once<Subscription>($"cancel:{subscriptionId}",
                find: async f =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, f);
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                write: async w =>
                {
                    var resp = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, w);
                    return resp.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no subscription.");
                }, c);

            return ToView(sub);
        });

    // ---- helpers ------------------------------------------------------------------------------------

    /// <summary>Derives the Maxio customer reference from the token's user name (no extra persistence).</summary>
    internal static string CustomerReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents,
        s.ProductPriceInCents is long p ? p / 100m : null,
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);

    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanView>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanView(p.Handle, p.Name ?? p.Handle, cents, cents / 100m, p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PerPage) return new PlanList(plans, false);
        }

        _logger.LogWarning("Plan list for the configured product family hit the {MaxPages}-page cap", MaxPages);
        return new PlanList(plans, true);
    }

    private async Task RequirePlanAsync(string handle, CancellationToken ct)
    {
        var list = await LoadPlansAsync(ct);
        if (list.Plans.Any(p => p.Handle == handle)) return;
        if (list.IsTruncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Plan list is incomplete; try again later.");
        _logger.LogInformation("Rejected unknown plan handle {Plan}", handle);
        throw new SubscriptionException(SubscriptionFailure.BadRequest, $"Unknown plan '{handle}'.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            var c = resp.Customer;
            return c is not null && c.Reference == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, string userRef, CancellationToken ct)
    {
        var email = userName.Trim();
        if (!IsEmail(email))
            throw new SubscriptionException(SubscriptionFailure.Unprocessable, "Account has no email address.");

        var customer = await _converge.Once<Customer>($"customer:{userRef}",
            find: f => FindCustomerAsync(userRef, f),
            write: async w =>
            {
                var resp = await _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = email.Split('@')[0],
                                LastName = "Shopper",
                                Email = email,
                                Reference = userRef,
                            },
                        },
                    }, NoRetry, w);
                return resp.Customer ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned no customer.");
            }, ct);

        return customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned a customer without an id.");
    }

    private static bool IsEmail(string s)
    {
        var at = s.IndexOf('@');
        return at > 0 && at < s.Length - 1 && !s.Contains(' ');
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var resp = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return resp.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var resp = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return resp.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Reads the subscription and requires it to belong to the caller; anything else is a 404.</summary>
    private async Task<Subscription> RequireOwnedAsync(string userRef, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub is not null)
        {
            var owner = sub.Customer?.Reference;
            if (owner is not null)
            {
                if (owner == userRef) return sub;
            }
            else
            {
                // customer not echoed: match against the caller's own customer's subscriptions
                var customer = await FindCustomerAsync(userRef, ct);
                if (customer?.Id is int cid
                    && (await ListSubscriptionsAsync(cid, ct)).Any(s => s.Id == subscriptionId))
                    return sub;
            }
        }
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    /// <summary>One budget for all the Maxio calls of an endpoint call, and the one translation ladder.</summary>
    private async Task<T> Run<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        // A write runs on the budget alone: a caller hanging up must not cut a write the provider may be carrying out.
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException<CreateCustomerError> ex) { throw Reject(ex, null); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Reject(ex, null); }
        catch (ApiException<RawError> ex) { throw Reject(ex, null); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Maxio call failed (HTTP {Status})", (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing provider error.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Maxio call budget of {Seconds}s exhausted", _settings.CallBudgetSeconds);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "Billing provider did not answer in time.");
        }
    }

    /// <summary>Provider refusals: its 4xx about the caller's request is the caller's to fix; auth/quota/5xx are ours.</summary>
    private SubscriptionException Reject(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio refused request: HTTP {Status} {Detail}", status, detail);
        return status switch
        {
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex),
            409 or 422 => new SubscriptionException(SubscriptionFailure.Conflict,
                "Billing rejected the request: " + (string.IsNullOrWhiteSpace(detail) ? "the subscription is not in a state that allows it." : detail), ex),
            >= 400 and < 500 and not (401 or 403 or 429) =>
                new SubscriptionException(SubscriptionFailure.BadRequest, "Billing rejected the request.", ex),
            _ => new SubscriptionException(SubscriptionFailure.Unavailable, "Billing provider unavailable.", ex),
        };
    }
}
