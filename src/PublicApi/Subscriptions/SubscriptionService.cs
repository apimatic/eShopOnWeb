using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}

/// <summary>
/// The one place that talks to Maxio. Every public member runs under a total time budget and
/// translates SDK failures into <see cref="SubscriptionException"/>.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int MaxPlanPages = 10;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Converge _converge;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, Converge converge, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _converge = converge;
        _logger = logger;
    }

    // ---- reads -------------------------------------------------------------------------------

    public Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            var products = await LoadOfferedProducts(token);
            return (IReadOnlyList<SubscriptionPlanDto>)products.Select(ToPlanDto).ToList();
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Run(true, ct, async token =>
        {
            var customer = await FindCustomer(CustomerReference(userName), token);
            if (customer?.Id is not int customerId) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId, token);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        });

    // ---- writes (run on the budget alone: a hang-up must not cut a write Maxio may be carrying out)

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
            if (string.IsNullOrWhiteSpace(handle))
                throw new SubscriptionException(422, "planHandle is required.");

            var offered = await LoadOfferedProducts(token);
            if (!offered.Any(p => p.Handle == handle))
                throw new SubscriptionException(422, $"Plan '{handle}' is not available.");

            var reference = CustomerReference(userName);
            var customer = await EnsureCustomer(userName, reference, token);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing system returned an incomplete customer.");

            var sub = await _converge.Once<Subscription>($"sub:{reference}:{handle}",
                async t => (await ListSubscriptions(customerId, t))
                    .FirstOrDefault(s => s.Product?.Handle == handle && s.State == SubscriptionState.Active),
                async t => Unwrap(await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                // No card is captured: bill by invoice (remittance) instead of automatic card collection.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, cancellationToken: t)),
                token);
            _logger.LogInformation("Subscribe: subscription {SubscriptionId} on plan {Plan}", sub.Id, handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            if (string.IsNullOrWhiteSpace(planHandle))
                throw new SubscriptionException(422, "planHandle is required.");
            var target = planHandle.Trim();

            var current = await OwnedSubscription(userName, subscriptionId, token);
            var offered = await LoadOfferedProducts(token);
            if (!offered.Any(p => p.Handle == target))
                throw new SubscriptionException(422, $"Plan '{target}' is not available.");

            if (current.Product?.Handle == target && IsLive(current)) return ToDto(current);
            if (!IsLive(current))
                throw new SubscriptionException(422, "Only an active subscription can switch plans.");

            var sub = await _converge.Once<Subscription>($"switch:{subscriptionId}:{target}",
                async t =>
                {
                    var s = Unwrap(await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t));
                    return s.Product?.Handle == target && IsLive(s) ? s : null;
                },
                async t =>
                {
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target },
                            },
                        }, cancellationToken: t);
                    // Answer with what Maxio now holds.
                    return Unwrap(await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t));
                },
                token);
            _logger.LogInformation("Switch: subscription {SubscriptionId} now on plan {Plan}", subscriptionId, target);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(false, ct, async token =>
        {
            var current = await OwnedSubscription(userName, subscriptionId, token);
            if (current.State == SubscriptionState.Canceled) return ToDto(current);

            var sub = await _converge.Once<Subscription>($"cancel:{subscriptionId}",
                async t =>
                {
                    var s = Unwrap(await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t));
                    return s.State == SubscriptionState.Canceled ? s : null;
                },
                async t => Unwrap(await _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t)),
                token);
            _logger.LogInformation("Cancel: subscription {SubscriptionId} is {State}", subscriptionId, sub.State);
            return ToDto(sub);
        });

    // ---- helpers -----------------------------------------------------------------------------

    private async Task<List<Product>> LoadOfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                }, cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null)!);
            if (items.Count < PlanPageSize) return all;
        }
        // Never present a truncated list as complete.
        throw new SubscriptionException(503, "The plan catalog is too large to read completely.");
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer is { } c && c.Reference == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomer(string userName, string reference, CancellationToken ct)
    {
        return await _converge.Once<Customer>($"cust:{reference}",
            t => FindCustomer(reference, t),
            async t =>
            {
                var user = await _userManager.FindByNameAsync(userName);
                var email = user?.Email ?? userName;
                var local = email.Split('@')[0];
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = local,
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: t);
                return r.Customer;
            }, ct);
    }

    private async Task<List<Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var r = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return r.Select(x => x.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    /// <summary>The subscription must belong to the caller's own Maxio customer, else 404.</summary>
    private async Task<Subscription> OwnedSubscription(string userName, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(userName), ct);
        if (customer?.Id is int customerId)
        {
            var mine = (await ListSubscriptions(customerId, ct)).FirstOrDefault(s => s.Id == subscriptionId);
            if (mine is not null) return mine;
        }
        throw new SubscriptionException(404, "Subscription not found.");
    }

    private static Subscription Unwrap(SubscriptionResponse r) =>
        r.Subscription ?? throw new SubscriptionException(502, "Billing system returned an empty subscription.");

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    /// <summary>Deterministic Maxio customer reference for an eShopOnWeb user (no PII in the reference).</summary>
    internal static string CustomerReference(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0,
        Price = (s.Product?.PriceInCents ?? s.ProductPriceInCents ?? 0) / 100m,
        State = s.State?.ToString(),
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    private SubscriptionException Rejected(ApiException ex, IReadOnlyList<string> errors)
    {
        var detail = string.Join(" ", errors);
        _logger.LogWarning(ex, "Maxio rejected the request ({Status}): {Detail}", (int)ex.StatusCode, detail);
        return new SubscriptionException(422, $"The billing system rejected the request: {detail}", ex);
    }

    /// <summary>Total budget + the one catch ladder translating SDK failures.</summary>
    private async Task<T> Run<T>(bool linkCaller, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = linkCaller ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && linkCaller)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Maxio call exceeded the {Budget} budget", Budget);
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new SubscriptionException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new SubscriptionException(502, "The billing system is unavailable.", ex);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            when (ex.Error.TryGetErrorListResponseModel(out var list))
        {
            throw Rejected(ex, list.Errors);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
            when (ex.Error.TryGetErrorListResponseModel(out var list))
        {
            throw Rejected(ex, list.Errors);
        }
        catch (ApiException ex)
        {
            // Covers ApiException<TError> and ResponseDeserializationException.
            _logger.LogWarning(ex, "Maxio answered {Status}", (int)ex.StatusCode);
            var (status, message) = ex is ResponseDeserializationException
                ? (502, "The billing system returned an unreadable response.")
                : (int)ex.StatusCode switch
                {
                    404 => (404, "Not found in the billing system."),
                    400 or 409 or 422 => (422, "The billing system rejected the request."),
                    429 => (503, "The billing system is busy; try again shortly."),
                    _ => (502, "The billing system is unavailable."),
                };
            throw new SubscriptionException(status, message, ex);
        }
    }
}
