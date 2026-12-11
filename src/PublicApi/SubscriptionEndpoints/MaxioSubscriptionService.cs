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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public enum SubscriptionFailure { PlanNotOffered, NoPlansAvailable, Rejected, Unavailable }

/// <summary>Caller-safe failure (never carries SDK types or secrets in its message).</summary>
public class SubscriptionServiceException : Exception
{
    public SubscriptionFailure Kind { get; }
    public SubscriptionServiceException(SubscriptionFailure kind, string message, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }
}

public interface ISubscriptionService
{
    Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userId, string email, string? planHandle);
    Task<(List<SubscriptionDto> Subscriptions, bool Truncated)> ListMineAsync(string userId, CancellationToken ct);
}

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 5;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);
    // Writes are never resent by the SDK; Converge owns all retrying of writes.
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

    // ---- plans -------------------------------------------------------------------------------

    public Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct) =>
        Guard(() => Bounded(ReadBudget, ct, c => ReadPlans(c)));

    private async Task<(List<SubscriptionPlanDto> Plans, bool Truncated)> ReadPlans(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product).Where(p => p is not null && !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null))
            {
                var cents = p!.PriceInCents ?? 0;
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = cents,
                    Price = cents / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (items.Count < PerPage) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return (plans, truncated);
    }

    // ---- subscribe ---------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(string userId, string email, string? planHandle) =>
        // A write runs on its own budget, never on the caller's abort token.
        Guard(() => Bounded(WriteBudget, CancellationToken.None, ct => Subscribe(userId, email, planHandle, ct)));

    private async Task<SubscriptionDto> Subscribe(string userId, string email, string? planHandle, CancellationToken ct)
    {
        // Invariant: only a plan the configured family currently offers may be subscribed to.
        var (plans, truncated) = await ReadPlans(ct);
        SubscriptionPlanDto? plan;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            // Default target: the most expensive plan offered (documented rule).
            plan = plans.OrderByDescending(p => p.PriceInCents).FirstOrDefault();
            if (plan is null)
                throw new SubscriptionServiceException(SubscriptionFailure.NoPlansAvailable, "No subscription plans are available.");
        }
        else
        {
            plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (truncated)
                    throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "The plan catalog could not be fully read.");
                throw new SubscriptionServiceException(SubscriptionFailure.PlanNotOffered, "The requested plan is not offered.");
            }
        }

        var customer = await _converge.Once($"cust:{userId}",
            c => FindCustomer(userId, c),
            c => CreateCustomer(userId, email, c), ct);

        var subReference = $"{userId}:{plan.Handle}";
        var sub = await _converge.Once($"sub:{subReference}",
            c => FindSubscriptionByReference(subReference, c),
            c => CreateSubscription(customer.Id!.Value, plan.Handle!, subReference, c), ct);

        return ToDto(sub);
    }

    private async Task<Customer?> FindCustomer(string userId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            var c = r.Customer;
            return c is not null && c.Id is not null && c.Reference == userId ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomer(string userId, string email, CancellationToken ct)
    {
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "eShopOnWeb",
                    Email = email,
                    Reference = userId,
                }
            }
        }, NoRetry, ct);
        return r.Customer ?? throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing provider returned an unreadable customer.");
    }

    private async Task<Subscription?> FindSubscriptionByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            var s = r.Subscription;
            return s is not null && s.Reference == reference ? s : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // Plans need no payment method, so the subscription must not use automatic (card) collection.
    // The site's billing architecture decides which non-automatic method is valid (Relationship
    // Invoicing: remittance; legacy statements: invoice) and the SDK does not expose it, so try
    // remittance and fall back to invoice only on a 422 refusal.
    private static readonly MaxioAdvancedBilling.Models.Enums.CollectionMethod[] CollectionMethods =
        { MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance, MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice };

    private async Task<Subscription> CreateSubscription(int customerId, string planHandle, string reference, CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = CollectionMethods[i],
                        }
                    }
                }, NoRetry, ct);
                return r.Subscription ?? throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing provider returned an unreadable subscription.");
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity && i + 1 < CollectionMethods.Length)
            {
                _logger.LogInformation("Maxio refused collection method {Method}; trying the next", CollectionMethods[i].Value);
            }
        }
    }

    // ---- my subscriptions --------------------------------------------------------------------

    public Task<(List<SubscriptionDto> Subscriptions, bool Truncated)> ListMineAsync(string userId, CancellationToken ct) =>
        Guard(() => Bounded(ReadBudget, ct, c => ReadMine(userId, c)));

    private async Task<(List<SubscriptionDto> Subscriptions, bool Truncated)> ReadMine(string userId, CancellationToken ct)
    {
        var customer = await FindCustomer(userId, ct);
        var result = new List<SubscriptionDto>();
        if (customer is null) return (result, false);

        var truncated = false;
        for (var page = 1; ; page++)
        {
            var items = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customer.Id,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);

            foreach (var s in items.Select(i => i.Subscription))
            {
                if (s is null || s.Customer?.Id != customer.Id) continue;
                // Scope to this app's product family.
                if (!string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(ToDto(s));
            }

            if (items.Count < PerPage) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return (result, truncated);
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            Id = s.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents / 100m,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CreatedAt = s.CreatedAt,
        };
    }

    private static async Task<T> Bounded<T>(TimeSpan budget, CancellationToken ct, Func<CancellationToken, Task<T>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        return await call(cts.Token);
    }

    /// <summary>The one ladder that turns SDK failures into caller-safe failures.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionServiceException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio call failed: HTTP {Status}: {Detail}", (int)ex.StatusCode, Describe(ex));
            var s = (int)ex.StatusCode;
            // Our credentials / our quota / unreadable answers: not the caller's fault.
            if (s is 401 or 403 or 429 or >= 500 || ex is ResponseDeserializationException)
                throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing provider unavailable.", ex);
            throw new SubscriptionServiceException(SubscriptionFailure.Rejected, "Billing provider rejected the request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable or timed out");
            throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing provider did not answer.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionServiceException(SubscriptionFailure.Unavailable, "Billing request timed out.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = null;
        switch (ex)
        {
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e:
                text = e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
                break;
            case ApiException<RawError> e:
                text = e.Error.ReadAsString();
                break;
        }
        text ??= ex.Message;
        return text.Length > 500 ? text[..500] : text;
    }
}
