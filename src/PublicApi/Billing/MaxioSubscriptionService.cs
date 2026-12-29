using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on Maxio Advanced Billing (system of record). Holds no local state:
/// every repeat is settled against Maxio's own records through <see cref="Converge"/>.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;

    // Writes are never resent by the SDK; the application owns repeats via Converge.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---- plans ---------------------------------------------------------------------------

    public Task<PlanCatalogResult> GetPlansAsync(CancellationToken ct) =>
        Guard(budget => ReadPlansAsync(budget), ct, write: false);

    private async Task<PlanCatalogResult> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);

            foreach (var p in batch.Select(b => b.Product))
            {
                if (string.IsNullOrEmpty(p.Handle) || p.ArchivedAt is not null)
                    continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (batch.Count < PageSize)
            {
                complete = true;
                break;
            }
        }
        return new PlanCatalogResult { Plans = plans, IsComplete = complete };
    }

    /// <summary>Invariant: a plan handle must be one the family offers. Fails closed.</summary>
    private async Task EnsureOfferedAsync(string planHandle, CancellationToken ct)
    {
        var catalog = await ReadPlansAsync(ct);
        if (!catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            throw new BillingException(BillingFailure.InvalidPlan, $"Plan '{planHandle}' is not offered.");
    }

    // ---- subscribe -----------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct) =>
        Guard(async budget =>
        {
            await EnsureOfferedAsync(planHandle, budget);
            var customer = await EnsureCustomerAsync(user, budget);
            var customerId = customer.Id ?? throw new BillingException(BillingFailure.Unavailable, "Billing customer is unavailable.");

            var sub = await _converge.Once($"subscribe:{user.Id}:{planHandle}",
                async c => (await ListLiveAsync(customerId, c))
                    .FirstOrDefault(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)),
                async c =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    // Invoice-style collection: the plans need no card on file (sandbox plans do not require one).
                                    PaymentCollectionMethod = CollectionMethod.Remittance,
                                },
                            },
                        }, NoRetry, c);
                    return created.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing returned no subscription.");
                }, budget);

            _logger.LogInformation("Subscribe user {UserId} plan {Plan}: subscription {SubscriptionId} state {State}",
                user.Id, planHandle, sub.Id, sub.State?.Value);
            return ToDto(sub);
        }, ct, write: true);

    // ---- list ----------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionDto>> ListAsync(BillingUser user, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async budget =>
        {
            var customer = await FindCustomerAsync(user.Id, budget);
            if (customer?.Id is not int customerId)
                return Array.Empty<SubscriptionDto>();
            return (await ListAllAsync(customerId, budget)).Select(ToDto).ToList();
        }, ct, write: false);

    // ---- switch --------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Guard(async budget =>
        {
            await EnsureOfferedAsync(planHandle, budget);
            await RequireOwnedAsync(user, subscriptionId, budget);

            var sub = await _converge.Once($"switch:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) ? s : null;
                },
                async c =>
                {
                    var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, NoRetry, c);
                    return r.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing returned no subscription.");
                }, budget);

            _logger.LogInformation("Switch user {UserId} subscription {SubscriptionId} to {Plan}", user.Id, subscriptionId, planHandle);
            return ToDto(sub);
        }, ct, write: true);

    // ---- cancel --------------------------------------------------------------------------

    public Task<SubscriptionDto> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct) =>
        Guard(async budget =>
        {
            await RequireOwnedAsync(user, subscriptionId, budget);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && IsEnded(s) ? s : null;
                },
                async c =>
                {
                    var r = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId,
                        }, NoRetry, c);
                    return r.Subscription ?? throw new BillingException(BillingFailure.Unavailable, "Billing returned no subscription.");
                }, budget);

            _logger.LogInformation("Cancel user {UserId} subscription {SubscriptionId}: state {State}", user.Id, subscriptionId, sub.State?.Value);
            return ToDto(sub);
        }, ct, write: true);

    // ---- helpers -------------------------------------------------------------------------

    private async Task<Customer> EnsureCustomerAsync(BillingUser user, CancellationToken budget)
    {
        var response = await _converge.Once($"customer:{user.Id}",
            async c => await FindCustomerAsync(user.Id, c) is { } found ? new CustomerResponse { Customer = found } : null,
            async c =>
            {
                var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
                if (string.IsNullOrWhiteSpace(email))
                    throw new BillingException(BillingFailure.Rejected, "The account has no email address.");
                var first = email.Split('@')[0];
                return await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(first) ? "Shopper" : first,
                                LastName = "Shopper",
                                Email = email,
                                Reference = user.Id,
                            },
                        },
                    }, NoRetry, c);
            }, budget);
        return response.Customer;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return string.Equals(r.Customer?.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListAllAsync(int customerId, CancellationToken ct)
    {
        var all = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return all.Select(a => a.Subscription)
            .Where(s => s is not null
                && s.Product is not null
                && string.Equals(s.Product.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal))
            .Select(s => s!)
            .ToList();
    }

    private async Task<List<Subscription>> ListLiveAsync(int customerId, CancellationToken ct) =>
        (await ListAllAsync(customerId, ct)).Where(s => !IsEnded(s)).ToList();

    /// <summary>Invariant: a subscription id must belong to the caller's own Maxio customer. Not owned == not found.</summary>
    private async Task RequireOwnedAsync(BillingUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(user.Id, ct);
        var sub = customer is null ? null : await ReadSubscriptionAsync(subscriptionId, ct);
        if (customer?.Id is null || sub?.Customer?.Id != customer.Id)
            throw new BillingException(BillingFailure.NotFound, "Subscription not found.");
    }

    private static bool IsEnded(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value ?? "unknown",
        IsActive = s.State == SubscriptionState.Active,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>
    /// One call budget for the whole operation; the single place SDK failures become caller-safe ones.
    /// A read is also cut by the caller hanging up; a write runs on the budget alone.
    /// </summary>
    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct, bool write)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.CallBudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var e) ? string.Join("; ", e.Errors) : null);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
        {
            throw Reject(ex, ex.Error.TryGetErrorListResponseModel(out var e) ? string.Join("; ", e.Errors) : null);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex)
        {
            throw Reject(ex, null);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> ex)
        {
            throw Reject(ex, null);
        }
        catch (ApiException ex)
        {
            // Case B (RawError) and ResponseDeserializationException
            _logger.LogError(ex, "Billing provider answered {Status}", (int)ex.StatusCode);
            throw new BillingException(
                (int)ex.StatusCode is 404 ? BillingFailure.NotFound : BillingFailure.Unavailable,
                "Billing is temporarily unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials missing or rejected");
            throw new BillingException(BillingFailure.Unavailable, "Billing is temporarily unavailable.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Billing provider unreachable or timed out");
            throw new BillingException(BillingFailure.Unavailable, "Billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || write)
        {
            throw new BillingException(BillingFailure.Unavailable, "Billing did not answer in time.");
        }
    }

    private BillingException Reject(ApiException ex, string? detail)
    {
        _logger.LogWarning("Billing provider refused with {Status}: {Detail}", (int)ex.StatusCode, detail);
        if ((int)ex.StatusCode == 422 || (int)ex.StatusCode == 400)
            return new BillingException(BillingFailure.Rejected, detail ?? "Billing refused the request.", ex);
        if ((int)ex.StatusCode == 404)
            return new BillingException(BillingFailure.NotFound, "Subscription not found.", ex);
        return new BillingException(BillingFailure.Unavailable, "Billing is temporarily unavailable.", ex);
    }
}
