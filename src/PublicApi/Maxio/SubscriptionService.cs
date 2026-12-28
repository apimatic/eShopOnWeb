using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place that talks to Maxio. Every SDK call goes through <see cref="Run{T}"/>: one total budget per
/// operation and one failure ladder.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PlanPageSize = 100;
    private const int MaxPlanPages = 20;
    private const int AssumedSubscriptionPageSize = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, MaxioSettings settings, Converge converge,
        UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _converge = converge;
        _users = users;
        _logger = logger;
    }

    // ---- plans -------------------------------------------------------------------------------------------

    public Task<PlanList> GetPlansAsync(CancellationToken ct) =>
        Run(true, ct, "list plans", token => LoadPlansAsync(token));

    private async Task<PlanList> LoadPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PlanPageSize,
            }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt is not null || string.IsNullOrEmpty(p.Handle)) continue;
                plans.Add(new PlanDto(p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value));
            }
            if (batch.Count < PlanPageSize) break;
        }
        return new PlanList(plans, truncated);
    }

    /// <summary>The handle must be one the configured family offers (checked before any write).</summary>
    private async Task EnsureOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.InvalidPlan, "planHandle is required.");
        var list = await LoadPlansAsync(ct);
        if (list.Plans.Any(p => p.Handle == planHandle)) return;
        if (list.Truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan catalog could not be fully read; try again later.");
        throw new SubscriptionException(SubscriptionFailure.InvalidPlan, $"'{planHandle}' is not an available plan.");
    }

    // ---- subscribe ---------------------------------------------------------------------------------------

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run(false, ct, "subscribe", async token =>
        {
            await EnsureOfferedPlanAsync(planHandle, token);
            var customer = await EnsureCustomerAsync(userName, token);
            var customerRef = CustomerReference(userName);

            var subscription = await _converge.Once($"subscribe:{customerRef}:{planHandle}",
                async t => (await ListCustomerSubscriptionsAsync(customer.Id!.Value, t))
                    .FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle && InFamily(s)),
                async t =>
                {
                    var existing = await ListCustomerSubscriptionsAsync(customer.Id!.Value, t);
                    var reference = $"{customerRef}/{planHandle}/{existing.Count + 1}";
                    var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customer.Id,
                                Reference = reference,
                                // No payment-capture flow exists in eShopOnWeb: collect by invoice instead of an automatic card charge.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, cancellationToken: t);
                    return response.Subscription!;
                }, token);

            _logger.LogInformation("Subscription {SubscriptionId} on plan {Plan} is active for {User}", subscription.Id, planHandle, Hash(customerRef));
            return ToDto(subscription);
        });

    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        return await _converge.Once($"customer:{reference}",
            t => FindCustomerAsync(reference, t),
            async t =>
            {
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email ?? userName;
                var local = email.Split('@')[0];
                var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "eShop" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: t);
                return response.Customer;
            }, ct);
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return response.Customer.Reference == reference && response.Customer.Id is not null ? response.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---- my subscriptions --------------------------------------------------------------------------------

    public Task<SubscriptionList> GetMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run(true, ct, "list subscriptions", async token =>
        {
            var customer = await FindCustomerAsync(CustomerReference(userName), token);
            if (customer is null) return new SubscriptionList(Array.Empty<SubscriptionDto>(), false);
            var all = await ListCustomerSubscriptionsAsync(customer.Id!.Value, token);
            // Paging of this list is not documented by the SDK: a full "default page" may hide more.
            var truncated = all.Count >= AssumedSubscriptionPageSize;
            return new SubscriptionList(all.Where(InFamily).Select(ToDto).ToList(), truncated);
        });

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var response = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return response.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    // ---- switch / cancel ---------------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(false, ct, "switch plan", async token =>
        {
            await GuardOwnershipAsync(userName, subscriptionId, token);
            await EnsureOfferedPlanAsync(planHandle, token);
            var result = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async t =>
                {
                    var s = await ReadAsync(subscriptionId, t);
                    return s.Product?.Handle == planHandle && IsLive(s) ? s : null;
                },
                async t =>
                {
                    var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, cancellationToken: t);
                    return response.Subscription!;
                }, token);
            _logger.LogInformation("Subscription {SubscriptionId} moved to plan {Plan}", subscriptionId, planHandle);
            return ToDto(result);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(false, ct, "cancel", async token =>
        {
            await GuardOwnershipAsync(userName, subscriptionId, token);
            var result = await _converge.Once($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = await ReadAsync(subscriptionId, t);
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async t =>
                {
                    var response = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new CancellationRequest { Subscription = new CancellationOptions() },
                    }, cancellationToken: t);
                    return response.Subscription!;
                }, token);
            _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
            return ToDto(result);
        });

    /// <summary>Caller must own the subscription (customer reference from the JWT identity) and it must be in the configured family.</summary>
    private async Task GuardOwnershipAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription s;
        try
        {
            s = await ReadAsync(subscriptionId, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.", ex.StatusCode, ex);
        }
        if (s.Customer?.Reference != CustomerReference(userName) || !InFamily(s))
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var response = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return response.Subscription ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    /// <summary>The single derivation of the Maxio customer reference from the authenticated identity.</summary>
    public static string CustomerReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    private bool InFamily(Subscription s) => s.Product?.ProductFamily?.Handle == _settings.ProductFamilyHandle;

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.CanceledAt);

    private static string Hash(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..10];

    /// <summary>
    /// One total budget per operation (reads also stop when the caller disconnects; writes run on the budget
    /// alone so a hang-up cannot cut a write Maxio is carrying out) and one ladder from SDK failures to
    /// <see cref="SubscriptionException"/>.
    /// </summary>
    private async Task<T> Run<T>(bool isRead, CancellationToken callerToken, string operation, Func<CancellationToken, Task<T>> call)
    {
        using var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(callerToken) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Reject(operation, ex, ex.Error.Match(e => string.Join("; ", e.Errors), raw => null));
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Reject(operation, ex, ex.Error.Match(e => string.Join("; ", e.Errors), raw => null));
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            throw Reject(operation, ex, null);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreadable response (HTTP {Status})", operation, (int)ex.StatusCode);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "The billing provider returned a response that could not be processed.", ex.StatusCode, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: timed out", operation);
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The billing provider did not answer in time.", null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: unreachable", operation);
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is unreachable.", null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or rejected", operation);
            throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing provider unavailable.", null, ex);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new SubscriptionException(SubscriptionFailure.Timeout, "The operation took too long.");
        }
    }

    private SubscriptionException Reject(string operation, ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Operation} failed: HTTP {Status} {Detail}", operation, status, detail);
        return status switch
        {
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Not found.", ex.StatusCode, ex),
            422 => new SubscriptionException(SubscriptionFailure.Rejected, string.IsNullOrWhiteSpace(detail) ? "The billing provider rejected the request." : detail, ex.StatusCode, ex),
            429 or 503 => new SubscriptionException(SubscriptionFailure.Unavailable, "The billing provider is temporarily unavailable.", ex.StatusCode, ex),
            _ => new SubscriptionException(SubscriptionFailure.Upstream, "Billing provider unavailable.", ex.StatusCode, ex),
        };
    }
}
