using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The single place that talks to Maxio Advanced Billing for subscriptions.
/// Writes run through <see cref="Settle"/> (one send, find-before and find-after).
/// </summary>
public class SubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Settle _settle;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, Settle settle,
        IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settle = settle;
        _options = options.Value;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------

    public Task<PlanListDto> ListPlansAsync(CancellationToken requestAborted) =>
        Run(ReadBudget, requestAborted, ct => ListPlansCoreAsync(ct));

    public Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userName, CancellationToken requestAborted) =>
        Run<IReadOnlyList<SubscriptionDto>>(ReadBudget, requestAborted, async ct =>
        {
            var customer = await FindCustomer(userName, ct);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId, ct);
            PlanListDto? plans = null;
            var result = new List<SubscriptionDto>();
            foreach (var s in subs)
            {
                var family = s.Product?.ProductFamily?.Handle;
                if (family is not null)
                {
                    if (!string.Equals(family, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)) continue;
                }
                else
                {
                    if (s.Product?.Handle is null) continue;
                    plans ??= await ListPlansCoreAsync(ct);
                    if (!plans.Plans.Any(p => p.Handle == s.Product.Handle)) continue;
                }
                result.Add(ToDto(s));
            }
            return result;
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? email, string? planHandle) =>
        Run(WriteBudget, CancellationToken.None, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");
            await RequireOffered(planHandle, ct);

            var customer = await EnsureCustomer(userName, email, ct);
            var customerId = customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing system returned an unusable customer.");

            var sub = await _settle.Once($"subscribe:{userName}:{planHandle}",
                async c => (await ListSubscriptions(customerId, c)).FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle),
                async (once, c) =>
                {
                    var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = CollectionMethodOrNull(),
                            },
                        },
                    }, requestOptions: once, cancellationToken: c);
                    return r.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing system returned no subscription.");
                }, ct);
            _logger.LogInformation("Subscription {SubscriptionId} held on customer {CustomerId}", sub.Id, customerId);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string? planHandle) =>
        Run(WriteBudget, CancellationToken.None, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(SubscriptionFailure.BadRequest, "planHandle is required.");
            await RequireOffered(planHandle, ct);
            var customerId = await RequireOwned(userName, subscriptionId, ct);

            var sub = await _settle.Once($"switch:{userName}:{subscriptionId}:{planHandle}",
                async c => (await ListSubscriptions(customerId, c)).FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && s.Product?.Handle == planHandle),
                async (once, c) =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, requestOptions: once, cancellationToken: c);
                    return r.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing system returned no subscription.");
                }, ct);
            _logger.LogInformation("Subscription {SubscriptionId} switched", subscriptionId);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId) =>
        Run(WriteBudget, CancellationToken.None, async ct =>
        {
            var customerId = await RequireOwned(userName, subscriptionId, ct);
            var sub = await _settle.Once($"cancel:{userName}:{subscriptionId}",
                async c => (await ListSubscriptions(customerId, c)).FirstOrDefault(s => s.Id == subscriptionId && !IsLive(s)),
                async (once, c) =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, requestOptions: once, cancellationToken: c);
                    return r.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Unavailable, "Billing system returned no subscription.");
                }, ct);
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(sub);
        });

    // ---- helpers -------------------------------------------------------------

    private CollectionMethod? CollectionMethodOrNull() =>
        CollectionMethod.TryGetKnownValue(_options.PaymentCollectionMethod?.Trim().ToLowerInvariant(), out var m) ? m : null;

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
    };

    private async Task<PlanListDto> ListPlansCoreAsync(CancellationToken ct)
    {
        var result = new PlanListDto();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _options.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                result.Plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }
            if (items.Count < PerPage) return result;
        }
        result.Truncated = true;
        _logger.LogWarning("Plan list reached the {MaxPages}-page cap; result is truncated", MaxPages);
        return result;
    }

    private async Task RequireOffered(string planHandle, CancellationToken ct)
    {
        var plans = await ListPlansCoreAsync(ct);
        if (plans.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (plans.Truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan catalog is too large to verify the requested plan.");
        throw new SubscriptionException(SubscriptionFailure.PlanNotOffered, "The requested plan is not offered.");
    }

    private async Task<Customer?> FindCustomer(string userName, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string userName, string? email, CancellationToken ct) =>
        _settle.Once($"customer:{userName}", c => FindCustomer(userName, c),
            async (once, c) =>
            {
                var local = userName.Split('@')[0];
                var name = string.IsNullOrWhiteSpace(local) ? "Customer" : local;
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = name,
                            LastName = name,
                            Email = string.IsNullOrWhiteSpace(email) ? userName : email,
                            Reference = userName,
                        },
                    },
                }, requestOptions: once, cancellationToken: c);
                return r.Customer;
            }, ct);

    private async Task<IReadOnlyList<Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return rows.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>Returns the caller's customer id when the subscription belongs to them; else NotFound.</summary>
    private async Task<int> RequireOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(userName, ct);
        if (customer?.Id is int id && (await ListSubscriptions(id, ct)).Any(s => s.Id == subscriptionId))
            return id;
        throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    /// <summary>One total deadline for everything inside; SDK failures become <see cref="SubscriptionException"/>.</summary>
    private async Task<T> Run<T>(TimeSpan budget, CancellationToken caller, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(budget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            _logger.LogError("Maxio call exceeded its {Budget} budget", budget);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.");
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio answered {Status} ({Type})", status, ex.GetType().Name);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system returned an unreadable response.", ex);
            if (status is 401 or 403 or 429 || status >= 500)
                throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unavailable.", ex);
            throw new SubscriptionException(SubscriptionFailure.Refused, detail ?? "The billing system rejected the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Maxio call timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Maxio credentials missing or unusable");
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing system is unavailable.", ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        ErrorListResponseModel? list = null;
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: e.Error.TryGetErrorListResponseModel(out list); break;
            case ApiException<MigrateSubscriptionProductError> e: e.Error.TryGetErrorListResponseModel(out list); break;
        }
        return list?.Errors.FirstOrDefault();
    }
}
