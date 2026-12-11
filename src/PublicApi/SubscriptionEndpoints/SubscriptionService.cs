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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public interface ISubscriptionService
{
    Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle);
    Task<(List<SubscriptionDto> Items, bool Truncated)> ListMineAsync(string userName, CancellationToken requestAborted);
}

public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 200, PlanMaxPages = 10;
    private const int SubPageSize = 50, SubMaxPages = 20;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _log;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> log)
    {
        _client = client; _settings = settings.Value; _converge = converge; _users = users; _log = log;
    }

    // ---- plans -------------------------------------------------------------------------------------------

    public async Task<(List<PlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReadBudget);
        return await Guard(() => ReadPlansAsync(cts.Token));
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        bool truncated = false;
        for (int page = 1; ; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = PlanPageSize,
                    }, cancellationToken: ct);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new SubscriptionException(502, "The configured product family was not found at the billing provider.", ex);
            }

            foreach (var p in batch.Select(b => b.Product))
            {
                if (p is null || p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    RequireCreditCard = p.RequireCreditCard,
                });
            }
            if (batch.Count < PlanPageSize) break;
            if (page >= PlanMaxPages) { truncated = true; break; }
        }
        if (truncated) _log.LogWarning("Plan list for family {Family} hit the page cap; result is truncated", _settings.ProductFamilyHandle);
        return (plans, truncated);
    }

    // ---- subscribe ---------------------------------------------------------------------------------------

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle)
    {
        // Writes run on their own budget, not the caller's abort token: a hang-up must not cut a write in flight.
        using var cts = new CancellationTokenSource(WriteBudget);
        return await Guard(() => SubscribeCoreAsync(userName, planHandle, cts.Token));
    }

    private async Task<SubscriptionDto> SubscribeCoreAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var (plans, truncated) = await ReadPlansAsync(ct);

        planHandle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            if (plans.Count == 1) planHandle = plans[0].Handle;
            else throw new SubscriptionException(400, "planHandle is required.");
        }

        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionException(truncated ? 503 : 400,
                truncated ? "The plan could not be verified because the plan list is incomplete." : $"'{planHandle}' is not an available plan.");
        }

        var customerRef = CustomerReference(userName);
        var customerId = await EnsureCustomerAsync(userName, customerRef, ct);

        var subRef = $"eshop:{customerRef}:{plan.Handle}";
        var subscription = await _converge.Once(subRef,
            c => FindSubscriptionAsync(subRef, c),
            async c => (await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = subRef,
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var method) ? method : null,
                        }
                    }
                }, cancellationToken: c)).Subscription!,
            ct);

        _log.LogInformation("Subscription {SubscriptionId} for {Reference} plan {Plan} state {State}",
            subscription.Id, subRef, plan.Handle, subscription.State?.Value);
        return ToDto(subscription);
    }

    private async Task<int> EnsureCustomerAsync(string userName, string customerRef, CancellationToken ct)
    {
        var customer = await _converge.Once(customerRef,
            c => FindCustomerAsync(customerRef, c),
            async c =>
            {
                var (first, last, email) = await DescribeUserAsync(userName);
                return (await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = email,
                                Reference = customerRef,
                            }
                        }
                    }, cancellationToken: c)).Customer;
            }, ct);

        if (customer.Id is not int id || !string.Equals(customer.Reference, customerRef, StringComparison.Ordinal))
            throw new SubscriptionException(502, "The billing provider returned an unexpected customer.");
        return id;
    }

    private async Task<(string First, string Last, string Email)> DescribeUserAsync(string userName)
    {
        var user = await _users.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userName;
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "eShopOnWeb", email);
    }

    // ---- my subscriptions --------------------------------------------------------------------------------

    public async Task<(List<SubscriptionDto> Items, bool Truncated)> ListMineAsync(string userName, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReadBudget);
        return await Guard(() => ListMineCoreAsync(CustomerReference(userName), cts.Token));
    }

    private async Task<(List<SubscriptionDto> Items, bool Truncated)> ListMineCoreAsync(string customerRef, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(customerRef, ct);
        var items = new List<SubscriptionDto>();
        if (customer?.Id is not int customerId) return (items, false);

        bool truncated = false;
        for (int page = 1; ; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = SubPageSize,
                }, cancellationToken: ct);

            foreach (var s in batch.Select(b => b.Subscription))
            {
                if (s?.Product?.ProductFamily?.Handle is { } fam
                    && string.Equals(fam, _settings.ProductFamilyHandle, StringComparison.Ordinal))
                    items.Add(ToDto(s));
            }
            if (batch.Count < SubPageSize) break;
            if (page >= SubMaxPages) { truncated = true; break; }
        }
        if (truncated) _log.LogWarning("Subscription list for customer {Customer} hit the page cap", customerRef);
        return (items, truncated);
    }

    // ---- lookups -----------------------------------------------------------------------------------------

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer is { } c && string.Equals(c.Reference, reference, StringComparison.Ordinal) ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription is { } s && string.Equals(s.Reference, reference, StringComparison.Ordinal) ? s : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private static string CustomerReference(string userName) => userName.Trim().ToLowerInvariant();

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        Id = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        Reference = s.Reference,
    };

    /// <summary>The one place SDK failures become caller-safe errors.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (SubscriptionException) { throw; }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            when (ex.Error.TryGetErrorListResponse1(out var list))
        {
            var detail = string.Join("; ", list.Errors);
            _log.LogWarning("Billing provider refused the subscription ({Status}): {Detail}", (int)ex.StatusCode, detail);
            throw new SubscriptionException(422, "The billing provider rejected the subscription request: " + detail, ex);
        }
        catch (ApiException ex)
        {
            _log.LogError(ex, "Billing provider answered {Status}", (int)ex.StatusCode);
            var s = (int)ex.StatusCode;
            if (s is 401 or 403) throw new SubscriptionException(502, "Billing provider unavailable.", ex);
            if (s == 429) throw new SubscriptionException(503, "Billing provider is busy; try again shortly.", ex);
            if (s == 422) throw new SubscriptionException(422, "The billing provider rejected the subscription request.", ex);
            if (s is >= 400 and < 500) throw new SubscriptionException(400, "The billing provider rejected the request.", ex);
            throw new SubscriptionException(502, "Billing provider error.", ex);
        }
        catch (SdkTimeoutException ex) { _log.LogError(ex, "Billing provider timed out"); throw new SubscriptionException(504, "Billing provider did not answer in time.", ex); }
        catch (SdkException ex) { _log.LogError(ex, "Billing provider call failed"); throw new SubscriptionException(502, "Billing provider unavailable.", ex); }
    }
}
