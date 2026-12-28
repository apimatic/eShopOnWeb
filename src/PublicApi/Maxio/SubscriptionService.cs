using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription use cases with Maxio Advanced Billing as the only state: the eShopOnWeb user is a Maxio customer
/// found by reference, and their subscriptions are the customer's subscriptions.
/// </summary>
public class SubscriptionService
{
    public const string CustomerReferencePrefix = "eshop-user:";
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly string _familyId;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _familyId = "handle:" + settings.Value.ProductFamilyHandle!.Trim();
        _converge = converge;
        _logger = logger;
    }

    // ---- public use cases -------------------------------------------------------------------------------------

    public Task<Listing<PlanDto>> GetPlansAsync(CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var (plans, truncated) = await ListPlansAsync(t);
            return new Listing<PlanDto>(plans.Select(ToPlanDto).ToList(), truncated);
        });

    public Task<Listing<SubscriptionDto>> GetMySubscriptionsAsync(SubscriberIdentity user, CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var customer = await FindCustomerAsync(user, t);
            if (customer is null) return new Listing<SubscriptionDto>(Array.Empty<SubscriptionDto>(), false);
            var (subs, truncated) = await ListCustomerSubscriptionsAsync(customer.Id!.Value, t);
            return new Listing<SubscriptionDto>(subs.Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity user, string planHandle, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var customer = await EnsureCustomerAsync(user, t);
            var customerId = customer.Id!.Value;
            var sub = await _converge.Once($"subscribe:{user.UserId}:{plan.Handle}",
                async c => (await ListCustomerSubscriptionsAsync(customerId, c)).Subs
                    .FirstOrDefault(s => IsLive(s) && Same(s.Product?.Handle, plan.Handle)),
                async c => (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription { ProductHandle = plan.Handle, CustomerId = customerId, PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance }
                    }
                }, cancellationToken: c)).Subscription ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider returned no subscription."),
                t);
            _logger.LogInformation("Subscribe user {UserId} plan {Plan} -> subscription {SubscriptionId} ({State})", user.UserId, plan.Handle, sub.Id, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchAsync(SubscriberIdentity user, long subscriptionId, string planHandle, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var customer = await FindCustomerAsync(user, t) ?? throw NotFound();
            var customerId = customer.Id!.Value;
            var owned = await RequireOwnedAsync(customerId, subscriptionId, t);
            if (!IsLive(owned))
                throw new SubscriptionException(SubscriptionFailure.Rejected, "The subscription is no longer active.");

            var sub = await _converge.Once($"switch:{subscriptionId}:{plan.Handle}",
                async c =>
                {
                    var current = (await ListCustomerSubscriptionsAsync(customerId, c)).Subs.FirstOrDefault(s => s.Id == (int)subscriptionId);
                    return current is not null && IsLive(current) && Same(current.Product?.Handle, plan.Handle) ? current : null;
                },
                async c => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = (int)subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: c)).Subscription ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider returned no subscription."),
                t);
            _logger.LogInformation("Switch user {UserId} subscription {SubscriptionId} -> plan {Plan}", user.UserId, subscriptionId, plan.Handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(SubscriberIdentity user, long subscriptionId, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var customer = await FindCustomerAsync(user, t) ?? throw NotFound();
            var customerId = customer.Id!.Value;
            await RequireOwnedAsync(customerId, subscriptionId, t);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var current = (await ListCustomerSubscriptionsAsync(customerId, c)).Subs.FirstOrDefault(s => s.Id == (int)subscriptionId);
                    return current is not null && !IsLive(current) ? current : null;
                },
                async c => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = (int)subscriptionId
                }, cancellationToken: c)).Subscription ?? throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "Billing provider returned no subscription."),
                t);
            _logger.LogInformation("Cancel user {UserId} subscription {SubscriptionId} -> {State}", user.UserId, subscriptionId, sub.State?.Value);
            return ToDto(sub);
        });

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static SubscriptionException NotFound() => new(SubscriptionFailure.NotFound, "Subscription not found.");

    private static string CustomerReference(SubscriberIdentity user) => CustomerReferencePrefix + user.UserId;

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    internal static bool IsLive(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Trialing || st == SubscriptionState.Assessing || st == SubscriptionState.Active
                              || st == SubscriptionState.SoftFailure || st == SubscriptionState.PastDue);

    private async Task<Customer?> FindCustomerAsync(SubscriberIdentity user, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = CustomerReference(user) }, cancellationToken: ct);
            return r.Customer.Id is not null && Same(r.Customer.Reference, CustomerReference(user)) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomerAsync(SubscriberIdentity user, CancellationToken ct) =>
        _converge.Once($"customer:{user.UserId}", c => FindCustomerAsync(user, c),
            async c =>
            {
                var local = (user.Email ?? "user").Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Shopper",
                            Email = user.Email ?? $"{user.UserId}@users.invalid",
                            Reference = CustomerReference(user)
                        }
                    }
                }, cancellationToken: c);
                return created.Customer;
            }, ct);

    private async Task<(List<Product> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = _familyId, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await ListPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => Same(p.Handle, planHandle));
        if (plan is not null) return plan;
        if (truncated) throw new SubscriptionException(SubscriptionFailure.Incomplete, "The plan catalog could not be read completely.");
        throw new SubscriptionException(SubscriptionFailure.InvalidPlan, "Unknown subscription plan.");
    }

    private async Task<(List<Subscription> Subs, bool Truncated)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var subs = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            subs.AddRange(batch.Select(b => b.Subscription).Where(s => s?.Id is not null && s.Customer?.Id == customerId)!);
            if (batch.Count < PageSize) return (subs, false);
        }
        return (subs, true);
    }

    private async Task<Subscription> RequireOwnedAsync(int customerId, long subscriptionId, CancellationToken ct)
    {
        var (subs, truncated) = await ListCustomerSubscriptionsAsync(customerId, ct);
        var sub = subs.FirstOrDefault(s => s.Id == subscriptionId);
        if (sub is not null) return sub;
        if (truncated) throw new SubscriptionException(SubscriptionFailure.Incomplete, "The subscription list could not be read completely.");
        throw NotFound();
    }

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle, Name = p.Name, Description = p.Description, PriceInCents = p.PriceInCents,
        Price = p.PriceInCents / 100m, Interval = p.Interval, IntervalUnit = p.IntervalUnit?.Value
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0, PlanHandle = s.Product?.Handle, PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Price = (s.ProductPriceInCents ?? s.Product?.PriceInCents) / 100m,
        State = s.State?.Value, IsActive = IsLive(s),
        NextBillingDate = s.NextAssessmentAt, CurrentPeriodEndsAt = s.CurrentPeriodEndsAt, CanceledAt = s.CanceledAt
    };

    /// <summary>
    /// One bounded call. Reads also stop when the caller disconnects; writes run on the budget alone so a hang-up
    /// never cuts a write the provider is already carrying out (the caller's retry then finds the record).
    /// Every SDK failure leaves here as a caller-safe SubscriptionException.
    /// </summary>
    private async Task<T> Run<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || write)
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing provider did not answer in time.");
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex) { throw Translate(ex, ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null); }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex) { throw Translate(ex, ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : null); }
        catch (ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> ex) { throw Translate(ex, ex.StatusCode); }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> ex) { throw Translate(ex, ex.StatusCode); }
        catch (ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> ex) { throw Translate(ex, ex.StatusCode); }
        catch (ApiException ex) { throw Translate(ex, ex.StatusCode); } // Case B raw errors and ResponseDeserializationException
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unavailable.", ex);
        }
    }

    private SubscriptionException Translate(ApiException ex, HttpStatusCode status, string? detail = null)
    {
        string? body = detail;
        try { body ??= (ex as ApiException<RawError>)?.Error.ReadAsString(); } catch { /* body is best-effort for logs */ }
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri} ({Type}) {Body}", (int)status, ex.Method, ex.RequestUri, ex.GetType().Name, body);
        return (int)status switch
        {
            401 or 403 => new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider is unavailable.", ex),
            429 => new SubscriptionException(SubscriptionFailure.Throttled, "The billing provider is busy; try again shortly.", ex),
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.", ex),
            400 or 409 or 422 => new SubscriptionException(SubscriptionFailure.Rejected, "The billing provider rejected the request.", ex),
            _ => new SubscriptionException(SubscriptionFailure.ProviderUnavailable, "The billing provider returned an unexpected response.", ex),
        };
    }
}
