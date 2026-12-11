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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The one place that talks to Maxio Advanced Billing (system of record for subscriptions).
/// Nothing is persisted locally: the user is tied to a Maxio customer through the customer reference.
/// </summary>
public class MaxioSubscriptionService
{
    public const string DefaultPlanHandle = "eshop-pro";

    private const int PlanPageSize = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly string[] TerminalStates = { "canceled", "expired", "failed_to_create" };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, UserManager<ApplicationUser> userManager, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _userManager = userManager;
        _logger = logger;
    }

    // ---- public operations ------------------------------------------------------------------

    public async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsComplete)> GetPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard(() => ListPlansAsync(cts.Token), "list plans");
    }

    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle)
    {
        var handle = string.IsNullOrWhiteSpace(planHandle) ? DefaultPlanHandle : planHandle.Trim();
        // Writes run on the budget alone: a caller hanging up must not cut a write Maxio is carrying out.
        using var cts = Budget(CancellationToken.None);
        var token = cts.Token;

        return await Guard(async () =>
        {
            // Invariant: the plan must be one the plan listing offers.
            var (plans, complete) = await ListPlansAsync(token);
            if (!plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            {
                if (!complete)
                    throw new SubscriptionException(503, "The plan list could not be read completely; please retry.");
                throw new SubscriptionException(400, $"Plan '{handle}' is not available.");
            }

            var customerRef = CustomerReference(username);
            var customer = await _converge.Once("customer:" + customerRef,
                t => FindCustomerAsync(customerRef, t),
                async t => (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = await BuildCustomerBodyAsync(username, customerRef)
                }, NoRetry, t)).Customer!,
                token);

            var subRef = $"{customerRef}:{handle}";
            var sub = await _converge.Once("subscription:" + subRef,
                t => FindSubscriptionAsync(subRef, customer.Id!.Value, handle, t),
                async t =>
                {
                    try
                    {
                        return (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customer.Id,
                                    Reference = subRef,
                                    // Plans take no payment method: invoiced (not auto-charged) collection.
                                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                                }
                            }
                        }, NoRetry, t)).Subscription!;
                    }
                    catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
                        when (ex.Error.TryGetErrorListResponse1(out var list))
                    {
                        // Provider validation messages (no personal data) help operators; never returned verbatim.
                        _logger.LogWarning("Maxio rejected subscription create: {Errors}", string.Join("; ", list.Errors ?? Array.Empty<string>()));
                        throw;
                    }
                },
                token);

            return ToDto(sub);
        }, "subscribe");
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return await Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            var customer = await FindCustomerAsync(CustomerReference(username), cts.Token);
            if (customer?.Id is not int id) return Array.Empty<SubscriptionDto>();
            var subs = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: cts.Token);
            return subs.Select(s => s.Subscription).Where(s => s is not null).Select(s => ToDto(s!)).ToList();
        }, "list subscriptions");
    }

    // ---- Maxio calls ------------------------------------------------------------------------

    private async Task<(IReadOnlyList<SubscriptionPlanDto>, bool)> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanDto>();
        var complete = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);

            foreach (var p in products.Select(x => x.Product).Where(x => x is not null && x.ArchivedAt is null))
            {
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = p!.Handle ?? "",
                    Name = p.Name ?? "",
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                });
            }

            if (products.Count < PlanPageSize) { complete = true; break; }
        }
        return (plans, complete);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
            return found is { Id: not null } && found.Reference == reference ? found : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, int customerId, string planHandle, CancellationToken ct)
    {
        try
        {
            var byRef = (await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
            if (byRef is not null && byRef.Reference == reference && byRef.Customer?.Id == customerId && IsLive(byRef))
                return byRef;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // none carries this reference
        }

        // A live subscription to the same plan made without our reference also counts.
        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return all.Select(s => s.Subscription)
            .FirstOrDefault(s => s is not null && s.Product?.Handle == planHandle && IsLive(s));
    }

    private async Task<MaxioAdvancedBilling.Models.CreateCustomerRequest> BuildCustomerBodyAsync(string username, string reference)
    {
        var user = await _userManager.FindByNameAsync(username);
        var email = user?.Email ?? username;
        var local = email.Split('@')[0];
        return new MaxioAdvancedBilling.Models.CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                LastName = "Customer",
                Email = email,
                Reference = reference,
            }
        };
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static string CustomerReference(string username) => "eshop:" + username.Trim().ToLowerInvariant();

    private static bool IsLive(Subscription s) =>
        s.State is null || !TerminalStates.Contains(s.State.Value);

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
    };

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>The single ladder translating SDK failures into caller-safe, distinct outcomes.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex) // typed, raw and ResponseDeserializationException all carry the status
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio {Operation} failed with HTTP {Status} ({Method} {Path})", what, status, ex.Method, ex.RequestUri?.AbsolutePath);
            if (ex is ResponseDeserializationException)
                throw new SubscriptionException(502, "The billing system returned a response that could not be processed.", ex);
            if (status is 401 or 403)
                throw new SubscriptionException(502, "The billing system is unavailable.", ex);
            if (status == 429)
                throw new SubscriptionException(503, "The billing system is temporarily unavailable; retry the same request.", ex);
            if (status is >= 400 and < 500 && status != 404)
                throw new SubscriptionException(422, "The billing system rejected the request.", ex);
            throw new SubscriptionException(502, "The billing system returned an error.", ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation} could not complete", what);
            throw new SubscriptionException(503, "The billing system did not answer; retrying the same request is safe.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unusable for {Operation}", what);
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
    }
}
