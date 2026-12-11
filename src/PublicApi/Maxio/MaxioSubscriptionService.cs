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
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioSubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
}

public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _converge = converge;
        _logger = logger;
    }

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Guard(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Budget);
            return await ReadPlansAsync(cts.Token);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct) =>
        Guard<IReadOnlyList<SubscriptionDto>>(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Budget);
            var user = await ResolveUserAsync(userName);
            var customer = await FindCustomerAsync(CustomerReference(user), cts.Token);
            if (customer?.Id is not int customerId) return Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptionsAsync(customerId, cts.Token);
            return subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) =>
        Guard(async () =>
        {
            // The write runs on the call budget alone: a caller hanging up must not cut a write Maxio may be carrying out.
            using var cts = new CancellationTokenSource(Budget);
            var token = cts.Token;

            var handle = string.IsNullOrWhiteSpace(planHandle) ? _settings.DefaultPlanHandle : planHandle.Trim();
            if (string.IsNullOrWhiteSpace(handle))
                throw new SubscriptionException(400, "planHandle is required.");

            // Invariant: only a handle the plans list offers may be subscribed to; checked before any write.
            var plans = await ReadPlansAsync(token);
            var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (plans.Truncated)
                    throw new SubscriptionException(502, "The plan list could not be read completely; try again later.");
                throw new SubscriptionException(400, $"Unknown plan '{handle}'.");
            }
            handle = plan.Handle;

            var user = await ResolveUserAsync(userName);
            var reference = CustomerReference(user);
            CollectionMethod.TryGetKnownValue(_settings.PaymentCollectionMethod, out var collectionMethod);

            var customer = await _converge.Once("customer:" + reference,
                c => FindCustomerAsync(reference, c),
                async c =>
                {
                    var (first, last) = SplitName(user);
                    var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = last,
                                Email = user.Email ?? userName,
                                Reference = reference,
                            }
                        }
                    }, cancellationToken: c);
                    _logger.LogInformation("Maxio customer created {CustomerId} for {Reference}", created.Customer.Id, reference);
                    return created.Customer;
                }, token);

            var customerId = customer.Id ?? throw new SubscriptionException(502, "Maxio returned a customer without an id.");

            var subscription = await _converge.Once($"subscription:{reference}:{handle}",
                async c => (await ListSubscriptionsAsync(customerId, c)).FirstOrDefault(s => IsLiveFor(s, handle)),
                async c =>
                {
                    var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collectionMethod,
                                Reference = $"eshop:{user.Id}:{handle}",
                            }
                        }
                    }, cancellationToken: c);
                    var s = created.Subscription ?? throw new SubscriptionException(502, "Maxio returned no subscription.");
                    _logger.LogInformation("Maxio subscription created {SubscriptionId} state {State}", s.Id, s.State?.Value);
                    return s;
                }, token);

            return ToDto(subscription);
        });

    // ---- reads ----

    private async Task<PlanList> ReadPlansAsync(CancellationToken ct)
    {
        var result = new PlanList();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { result.Truncated = true; break; }
            var items = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PER_PAGE,
            }, cancellationToken: ct);
            foreach (var p in items.Select(i => i.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                var cents = p.PriceInCents ?? 0;
                result.Plans.Add(new PlanDto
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
            if (items.Count < PER_PAGE) break;
        }
        return result;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return string.Equals(r.Customer.Reference, reference, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return rows.Select(r => r.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    // ---- helpers ----

    private static bool IsLiveFor(Subscription s, string planHandle) =>
        string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal)
        && !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired
             || s.State == SubscriptionState.FailedToCreate);

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.CurrentBillingAmountInCents ?? s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents / 100m,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt,
        };
    }

    private async Task<ApplicationUser> ResolveUserAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user:" + user.Id;

    private static (string First, string Last) SplitName(ApplicationUser user)
    {
        var local = (user.Email ?? user.UserName ?? "shopper").Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        if (parts.Length == 0) return ("Shopper", "eShopOnWeb");
        return parts.Length == 1 ? (Cap(parts[0]), "eShopOnWeb") : (Cap(parts[0]), Cap(parts[^1]));
    }

    // One ladder translating every SDK failure kind into a SubscriptionException with a caller-safe message.
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.TryGetErrorListResponse1(out var list) ? string.Join("; ", list.Errors) : "request rejected";
            _logger.LogWarning("Maxio CreateSubscription refused: {Status} {Detail}", (int)ex.StatusCode, detail);
            throw Map(ex.StatusCode, detail, ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            _logger.LogWarning("Maxio CreateCustomer refused: {Status}", (int)ex.StatusCode);
            throw Map(ex.StatusCode, "Maxio rejected the customer details.", ex);
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio call failed: {Status} {Body}", (int)ex.StatusCode, Truncate(ex.Error.ReadAsString()));
            throw Map(ex.StatusCode, "Billing provider request failed.", ex);
        }
        catch (ApiException ex)
        {
            // includes ResponseDeserializationException and typed errors of other operations
            _logger.LogError(ex, "Maxio returned an unusable response: {Status}", (int)ex.StatusCode);
            throw Map(ex.StatusCode, "Billing provider request failed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio unreachable or misconfigured");
            throw new SubscriptionException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(504, "The billing provider did not answer in time.", ex);
        }
    }

    // Provider-side auth/quota failures are ours, not the caller's: 5xx. Other 4xx are the caller's to fix.
    private static SubscriptionException Map(HttpStatusCode status, string message, Exception inner)
    {
        var code = (int)status;
        if (code is 401 or 403) return new SubscriptionException(502, "Billing provider unavailable.", inner);
        if (code == 429) return new SubscriptionException(503, "Temporarily unavailable.", inner);
        if (code == 404) return new SubscriptionException(502, "Billing provider resource not found.", inner);
        if (code >= 400 && code < 500) return new SubscriptionException(code, message, inner);
        return new SubscriptionException(502, "Billing provider unavailable.", inner);
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
