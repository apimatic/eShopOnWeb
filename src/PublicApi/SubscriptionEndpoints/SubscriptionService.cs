using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionService
{
    Task<(List<SubscriptionPlanDto> Plans, bool IsComplete)> ListPlansAsync(CancellationToken requestAborted);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle);
    Task<List<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken requestAborted);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId);
}

/// <summary>
/// Subscriptions for the calling eShop user, with Maxio Advanced Billing as the system of record.
/// Nothing is stored locally: the Maxio customer is found by its reference (the eShop user id) and
/// all subscription state is read back from Maxio.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int PER_PAGE = 100;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly MaxioGate _gate;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, Converge converge,
        MaxioGate gate, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _gate = gate;
        _users = users;
        _logger = logger;
    }

    // ---- public operations -------------------------------------------------------------------------

    public Task<(List<SubscriptionPlanDto> Plans, bool IsComplete)> ListPlansAsync(CancellationToken requestAborted) =>
        Guard("list-plans", requestAborted, async ct =>
        {
            var (products, complete) = await ReadPlansAsync(ct);
            return (products.Select(ToPlanDto).ToList(), complete);
        });

    public Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle) =>
        Guard("subscribe", null, async ct =>
        {
            var handle = RequireHandle(planHandle);
            await RequireOfferedPlanAsync(handle, ct);
            var user = await ResolveUserAsync(caller);
            var customerId = await EnsureCustomerAsync(user, ct);

            // its own turn, after the customer step has returned: key = user + plan
            var held = await _converge.Once($"subscribe:{user.Id}:{handle}",
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => IsLive(s) && HandleOf(s) == handle),
                async c =>
                {
                    var response = await _gate.RunAsync(() => _client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = handle,
                                    CustomerId = customerId,
                                    // plans need no card: collect by invoice instead of an automatic signup charge
                                    PaymentCollectionMethod = CollectionMethod.Remittance
                                }
                            }
                        }, cancellationToken: c), c);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Subscribe ok: user {User} plan {Plan} subscription {Id} state {State}",
                user.Id, handle, held.Id, held.State?.Value);
            return ToDto(held);
        });

    public Task<List<SubscriptionDto>> ListMineAsync(ClaimsPrincipal caller, CancellationToken requestAborted) =>
        Guard("my-subscriptions", requestAborted, async ct =>
        {
            var user = await ResolveUserAsync(caller);
            var customerId = await FindCustomerIdAsync(user.Id, ct);
            if (customerId is null) return new List<SubscriptionDto>(); // never create a customer on a read
            return (await ListSubscriptionsAsync(customerId.Value, ct)).Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle) =>
        Guard("switch", null, async ct =>
        {
            var handle = RequireHandle(planHandle);
            await RequireOfferedPlanAsync(handle, ct);
            var user = await ResolveUserAsync(caller);
            var customerId = await RequireOwnedAsync(user, subscriptionId, ct);

            var done = await _converge.Once($"sub:{user.Id}:{subscriptionId}",
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && IsLive(s) && HandleOf(s) == handle),
                async c =>
                {
                    var response = await _gate.RunAsync(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = handle,
                                    PreservePeriod = true
                                }
                            }
                        }, cancellationToken: c), c);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Switch ok: user {User} subscription {Id} plan {Plan}", user.Id, subscriptionId, handle);
            return ToDto(done);
        });

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId) =>
        Guard("cancel", null, async ct =>
        {
            var user = await ResolveUserAsync(caller);
            var customerId = await RequireOwnedAsync(user, subscriptionId, ct);

            var done = await _converge.Once($"sub:{user.Id}:{subscriptionId}",
                async c => (await ListSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => s.Id == subscriptionId && s.State == SubscriptionState.Canceled),
                async c =>
                {
                    var response = await _gate.RunAsync(() => _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId
                        }, cancellationToken: c), c);
                    return response.Subscription ?? throw new SubscriptionException(502, "Billing provider returned no subscription.");
                }, ct);

            _logger.LogInformation("Cancel ok: user {User} subscription {Id}", user.Id, subscriptionId);
            return ToDto(done);
        });

    // ---- Maxio reads --------------------------------------------------------------------------------

    private async Task<(List<Product> Products, bool Complete)> ReadPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var batch = await _gate.RunAsync(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = p,
                    PerPage = PER_PAGE
                }, cancellationToken: ct), ct);

            all.AddRange(batch.Select(b => b.Product).Where(x => x is { Handle: not null } && x.ArchivedAt is null)!);
            if (batch.Count < PER_PAGE) return (all, true);
        }
        return (all, false); // cap reached: caller must not treat this as the complete set
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, complete) = await ReadPlansAsync(ct);
        if (plans.Any(p => p.Handle == handle)) return;
        if (!complete) throw new SubscriptionException(502, "The plan listing could not be read completely.");
        throw new SubscriptionException(400, $"'{handle}' is not an available subscription plan.");
    }

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _gate.RunAsync(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct), ct);
            var customer = response.Customer;
            return customer?.Reference == reference ? customer.Id : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null; // the only "absent" signal; any other failure is an error, not an absence
        }
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _converge.Once($"customer:{user.Id}",
            async c => await FindCustomerIdAsync(user.Id, c) is { } id ? new CustomerHandle(id) : null,
            async c =>
            {
                var (first, last) = SplitName(user);
                var response = await _gate.RunAsync(() => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = user.Email ?? user.UserName ?? user.Id,
                                Reference = user.Id
                            }
                        }
                    }, cancellationToken: c), c);
                var id = response.Customer?.Id ?? throw new SubscriptionException(502, "Billing provider returned no customer.");
                return new CustomerHandle(id);
            }, ct);
        return customer.Id;
    }

    private async Task<int> RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(user.Id, ct)
                         ?? throw new SubscriptionException(404, "Subscription not found.");
        var mine = await ListSubscriptionsAsync(customerId, ct);
        if (mine.All(s => s.Id != subscriptionId))
            throw new SubscriptionException(404, "Subscription not found.");
        return customerId;
    }

    private async Task<List<MaxioAdvancedBilling.Models.Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await _gate.RunAsync(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct), ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).ToList()!;
    }

    // ---- helpers -----------------------------------------------------------------------------------

    private sealed record CustomerHandle(int Id);

    private static readonly string[] DeadStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    private static bool IsLive(MaxioAdvancedBilling.Models.Subscription s) =>
        s.State is { } st && !DeadStates.Contains(st.Value);

    private static string? HandleOf(MaxioAdvancedBilling.Models.Subscription s) => s.Product?.Handle;

    private static string RequireHandle(string? handle) =>
        string.IsNullOrWhiteSpace(handle)
            ? throw new SubscriptionException(400, "planHandle is required.")
            : handle.Trim();

    private static (string First, string Last) SplitName(ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "customer").Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Customer";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        return (first, last);
    }

    private static SubscriptionPlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        RequiresPaymentMethod = p.RequireCreditCard ?? false
    };

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? 0) / 100m,
        State = s.State?.Value,
        IsActive = s.State is { } st && (st == SubscriptionState.Active || st == SubscriptionState.Trialing),
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt
    };

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal caller)
    {
        var name = caller.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    /// <summary>
    /// The one place SDK failures become caller-facing ones. Reads run under the request's abort token plus the
    /// budget; writes run on the budget alone so a hang-up never cuts a write the provider is carrying out.
    /// </summary>
    private async Task<T> Guard<T>(string op, CancellationToken? requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = requestAborted is { } ra
            ? CancellationTokenSource.CreateLinkedTokenSource(ra)
            : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted is { IsCancellationRequested: true })
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("{Op}: call budget exceeded", op);
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            throw Translate(op, ex);
        }
    }

    private SubscriptionException Translate(string op, SdkException ex)
    {
        switch (ex)
        {
            case ApiException api:
                var detail = Detail(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("{Op}: provider answered {Status}: {Detail}", op, status, detail);
                return status switch
                {
                    404 => new SubscriptionException(404, "Not found.", ex),
                    422 or 400 => new SubscriptionException(422, string.IsNullOrEmpty(detail) ? "The billing provider rejected the request." : detail, ex),
                    429 => new SubscriptionException(503, "Temporarily unavailable.", ex) { RetryAfterSeconds = 30 },
                    _ => new SubscriptionException(502, "The billing provider is unavailable.", ex)
                };
            case SdkTimeoutException:
                _logger.LogWarning(ex, "{Op}: provider timed out", op);
                return new SubscriptionException(504, "The billing provider did not answer in time.", ex);
            default: // connection failures, missing credentials
                _logger.LogError(ex, "{Op}: provider call failed", op);
                return new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string Detail(ApiException api)
    {
        string? text = api switch
        {
            ApiException<CreateSubscriptionError> a when a.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
            ApiException<MigrateSubscriptionProductError> a when a.Error.TryGetErrorListResponseModel(out var l) => string.Join("; ", l.Errors),
            ApiException<RawError> a => Truncate(a.Error.ReadAsString()),
            _ => null
        };
        return text ?? "";
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
