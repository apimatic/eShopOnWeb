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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        UserManager<ApplicationUser> userManager, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _converge = converge;
        _userManager = userManager;
        _logger = logger;
    }

    // Key builders shared by the find and the write, so they always agree.
    internal static string CustomerKey(string userName) => $"eshop-user:{userName.Trim().ToLowerInvariant()}";
    internal static string SubscriptionKey(string customerKey, string planHandle) => $"{customerKey}:{planHandle}";

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard(() => ReadPlansAsync(cts.Token));
    }

    public async Task<SubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken ct)
    {
        // Writes run on the call budget alone: a caller hanging up must not cut a write Maxio may already be carrying out.
        using var cts = Bounded(CancellationToken.None);
        var token = cts.Token;
        return await Guard(async () =>
        {
            // Invariant: the handle must be one this application offers (the family's plan list).
            var plans = await ReadPlansAsync(token);
            var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (plans.Truncated)
                    throw new SubscriptionException((int)HttpStatusCode.ServiceUnavailable,
                        "The plan list could not be read in full, so the plan could not be confirmed. Try again later.");
                throw new SubscriptionException((int)HttpStatusCode.BadRequest, $"Plan '{planHandle}' is not offered.");
            }

            var customerKey = CustomerKey(userName);
            await _converge.Once(customerKey,
                t => FindCustomerAsync(customerKey, t),
                t => CreateCustomerAsync(userName, customerKey, t),
                token);

            var subscriptionKey = SubscriptionKey(customerKey, plan.Handle);
            var created = false;
            var subscription = await _converge.Once(subscriptionKey,
                t => FindSubscriptionAsync(subscriptionKey, t),
                t =>
                {
                    created = true;
                    return CreateSubscriptionAsync(customerKey, plan.Handle, subscriptionKey, t);
                },
                token);

            _logger.LogInformation("Subscribe {Outcome}: plan {Plan}, subscription {SubscriptionId}",
                created ? "created" : "found-existing", plan.Handle, subscription.Id);
            return ToInfo(subscription, plan);
        });
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(string userName, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await Guard<IReadOnlyList<SubscriptionInfo>>(async () =>
        {
            var customer = await FindCustomerAsync(CustomerKey(userName), cts.Token);
            if (customer?.Id is not { } customerId)
                return Array.Empty<SubscriptionInfo>();

            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: cts.Token);
            return subs.Where(s => s.Subscription is not null).Select(s => ToInfo(s.Subscription!, null)).ToList();
        });
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanInfo>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);

            foreach (var item in items)
            {
                var p = item.Product;
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanInfo(p.Handle, p.Name ?? p.Handle, p.Description, cents, cents / 100m,
                    p.Interval, p.IntervalUnit?.Value));
            }

            if (items.Count < PageSize) break;
            if (page >= MaxPages) { truncated = true; break; }
        }
        return new PlanList(plans, truncated);
    }

    private async Task<Customer?> FindCustomerAsync(string customerKey, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerKey }, cancellationToken: ct);
            var c = response.Customer;
            return c is not null && c.Reference == customerKey ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string userName, string customerKey, CancellationToken ct)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? userName;
        var local = email.Split('@')[0];
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                        LastName = "Customer",
                        Email = email,
                        Reference = customerKey,
                    }
                }
            }, cancellationToken: ct);
        return response.Customer
            ?? throw new SubscriptionException((int)HttpStatusCode.BadGateway, "Billing provider returned no customer.");
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string key, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = key }, cancellationToken: ct);
            var s = response.Subscription;
            return s is not null && s.Reference == key ? s : null;
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<MaxioSubscription> CreateSubscriptionAsync(
        string customerKey, string planHandle, string subscriptionKey, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerReference = customerKey,
                        Reference = subscriptionKey,
                        // Plans need no card capture: bill by invoice instead of charging a stored payment method.
                        PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                    }
                }
            }, cancellationToken: ct);
        return response.Subscription
            ?? throw new SubscriptionException((int)HttpStatusCode.BadGateway, "Billing provider returned no subscription.");
    }

    private static SubscriptionInfo ToInfo(MaxioSubscription s, PlanInfo? plan)
    {
        var cents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? plan?.PriceInCents;
        return new SubscriptionInfo(
            s.Id, s.Reference,
            s.Product?.Handle ?? plan?.Handle,
            s.Product?.Name ?? plan?.Name,
            cents,
            cents / 100m,
            s.State?.Value,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt);
    }

    /// <summary>One boundary: converts every provider/SDK failure into a caller-safe SubscriptionException.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response (HTTP {Status}).", (int)ex.StatusCode);
            throw new SubscriptionException((int)HttpStatusCode.BadGateway,
                "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            LogApi(ex);
            // 401/403/429 concern OUR credentials or quota; any other provider refusal is not something the caller can act on either.
            throw new SubscriptionException((int)HttpStatusCode.BadGateway, "The billing provider rejected the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out.");
            throw new SubscriptionException((int)HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed.");
            throw new SubscriptionException((int)HttpStatusCode.BadGateway, "The billing provider is unavailable.", ex);
        }
    }

    private void LogApi(ApiException ex)
    {
        string? body = null;
        if (ex is ApiException<RawError> raw)
            body = raw.Error.ReadAsString();
        else if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> cs && cs.Error.TryGetErrorListResponse1(out var list))
            body = System.Text.Json.JsonSerializer.Serialize(list);
        else if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> cc && cc.Error.TryGetCustomerErrorResponse1(out var cust))
            body = System.Text.Json.JsonSerializer.Serialize(cust);
        _logger.LogWarning("Maxio {Method} {Uri} returned {Status}. {Body}",
            ex.Method, ex.RequestUri?.GetLeftPart(UriPartial.Path), (int)ex.StatusCode, body);
    }
}
