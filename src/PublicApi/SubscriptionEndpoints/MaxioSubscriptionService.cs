using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription billing backed by Maxio Advanced Billing (system of record).
/// Every write follows one order: read what the user holds -> write -> after a refusal / transport failure
/// read again. A fixed set of striped gates serializes concurrent requests of one user inside the process.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionBillingService
{
    private const int MaxPlanPages = 20;
    private const int PlanPageSize = 200;
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    // Fixed-size, so nothing grows with the number of users and nothing outlives a request.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _logger = logger;
    }

    // ---- public operations ------------------------------------------------------------------

    public Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated)> ListPlansAsync(CancellationToken ct) =>
        Run(false, ct, token => FetchPlans(token));

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string username, CancellationToken ct)
    {
        var reference = Normalize(username);
        return await Run(false, ct, async token =>
        {
            var customerId = await FindCustomerId(reference, token);
            if (customerId is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListSubscriptions(customerId.Value, token);
            return subs.Select(ToDto).ToList();
        });
    }

    public Task<SubscriptionDto> SubscribeAsync(string username, string planHandle, CancellationToken ct)
    {
        var reference = Normalize(username);
        return Run(true, ct, async token =>
        {
            await RequireOfferedPlan(planHandle, token);
            using var gate = await Enter(reference, token);

            var customerId = await EnsureCustomer(username, reference, token);

            var held = FindLiveOnPlan(await ListSubscriptions(customerId, token), planHandle);
            if (held is not null) return ToDto(held);

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                // Plans need no card on file: the customer is billed by invoice (remittance).
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    },
                    cancellationToken: token);
                if (response.Subscription?.Id is not null)
                {
                    _logger.LogInformation("Subscribe: created subscription {SubscriptionId} for customer {CustomerId}", response.Subscription.Id, customerId);
                    return ToDto(response.Subscription);
                }
                throw new InvalidOperationException("Maxio returned no subscription.");
            }
            catch (Exception ex) when (IsSettleable(ex, token))
            {
                var settled = await ReadAgain(ex, token, async () =>
                    FindLiveOnPlan(await ListSubscriptions(customerId, token), planHandle));
                if (settled is not null)
                {
                    _logger.LogInformation("Subscribe: settled by re-read, subscription {SubscriptionId}", settled.Id);
                    return ToDto(settled);
                }
                throw Translate(ex);
            }
        });
    }

    public Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string planHandle, CancellationToken ct)
    {
        var reference = Normalize(username);
        return Run(true, ct, async token =>
        {
            await RequireOfferedPlan(planHandle, token);
            using var gate = await Enter(reference, token);

            var customerId = await FindCustomerId(reference, token) ?? throw NotFound();
            var owned = FindOwned(await ListSubscriptions(customerId, token), subscriptionId);
            if (IsLive(owned) && owned.Product?.Handle == planHandle) return ToDto(owned);

            try
            {
                var response = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    },
                    cancellationToken: token);
                if (response.Subscription?.Id is not null)
                {
                    _logger.LogInformation("Switch: subscription {SubscriptionId} migrated", subscriptionId);
                    return ToDto(response.Subscription);
                }
                throw new InvalidOperationException("Maxio returned no subscription.");
            }
            catch (Exception ex) when (IsSettleable(ex, token))
            {
                var settled = await ReadAgain(ex, token, async () =>
                {
                    var s = FindOwned(await ListSubscriptions(customerId, token), subscriptionId);
                    return IsLive(s) && s.Product?.Handle == planHandle ? s : null;
                });
                if (settled is not null) return ToDto(settled);
                throw Translate(ex);
            }
        });
    }

    public Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken ct)
    {
        var reference = Normalize(username);
        return Run(true, ct, async token =>
        {
            using var gate = await Enter(reference, token);

            var customerId = await FindCustomerId(reference, token) ?? throw NotFound();
            var owned = FindOwned(await ListSubscriptions(customerId, token), subscriptionId);
            if (!IsLive(owned)) return ToDto(owned);

            try
            {
                var response = await _client.SubscriptionStatus.CancelSubscription(
                    new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: token);
                if (response.Subscription?.Id is not null)
                {
                    _logger.LogInformation("Cancel: subscription {SubscriptionId} canceled", subscriptionId);
                    return ToDto(response.Subscription);
                }
                throw new InvalidOperationException("Maxio returned no subscription.");
            }
            catch (Exception ex) when (IsSettleable(ex, token))
            {
                var settled = await ReadAgain(ex, token, async () =>
                {
                    var s = FindOwned(await ListSubscriptions(customerId, token), subscriptionId);
                    return IsLive(s) ? null : s;
                });
                if (settled is not null) return ToDto(settled);
                throw Translate(ex);
            }
        });
    }

    // ---- reads ------------------------------------------------------------------------------

    private async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated)> FetchPlans(CancellationToken token)
    {
        var plans = new List<SubscriptionPlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { truncated = true; break; }
            var products = await CallRead(() => _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: token));
            foreach (var p in products)
            {
                var product = p.Product;
                if (product?.Handle is null || product.ArchivedAt is not null) continue;
                plans.Add(new SubscriptionPlanDto
                {
                    Handle = product.Handle,
                    Name = product.Name,
                    PriceInCents = product.PriceInCents,
                    Price = product.PriceInCents is { } c ? c / 100m : null,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit?.Value,
                });
            }
            if (products.Count < PlanPageSize) break;
        }
        return (plans, truncated);
    }

    private async Task RequireOfferedPlan(string planHandle, CancellationToken token)
    {
        var (plans, truncated) = await FetchPlans(token);
        if (plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))) return;
        if (truncated) throw new SubscriptionBillingException(503, "The plan catalog is temporarily unavailable.");
        throw new SubscriptionBillingException(400, "Unknown subscription plan.");
    }

    private async Task<int?> FindCustomerId(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
            var customer = response.Customer;
            if (customer?.Id is null || !string.Equals(customer.Reference, reference, StringComparison.Ordinal))
                throw new SubscriptionBillingException(502, "Billing provider returned an unexpected response.");
            return customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not SubscriptionBillingException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> EnsureCustomer(string username, string reference, CancellationToken token)
    {
        var existing = await FindCustomerId(reference, token);
        if (existing is not null) return existing.Value;

        var email = await ResolveEmail(username);
        var local = email.Split('@')[0];
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "eShop",
                            Email = email,
                            Reference = reference,
                        },
                    },
                },
                cancellationToken: token);
            if (created.Customer?.Id is { } id) return id;
            throw new InvalidOperationException("Maxio returned no customer.");
        }
        catch (Exception ex) when (IsSettleable(ex, token))
        {
            var found = await ReadAgain(ex, token, async () => await FindCustomerId(reference, token));
            if (found is { } id) return id;
            throw Translate(ex);
        }
    }

    private async Task<string> ResolveEmail(string username)
    {
        var user = await _userManager.FindByNameAsync(username);
        var candidate = user?.Email ?? username;
        if (!MailAddress.TryCreate(candidate, out _))
            throw new SubscriptionBillingException(422, "The account has no valid e-mail address to bill.");
        return candidate;
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptions(int customerId, CancellationToken token)
    {
        var list = await CallRead(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: token));
        return list
            .Select(s => s.Subscription)
            .Where(s => s?.Id is not null
                        && string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal))
            .Select(s => s!)
            .ToList();
    }

    private static async Task<T> CallRead<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not SubscriptionBillingException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    // ---- domain helpers ---------------------------------------------------------------------

    private static Subscription? FindLiveOnPlan(IEnumerable<Subscription> subs, string handle) =>
        subs.Where(s => IsLive(s) && s.Product?.Handle == handle).OrderBy(s => s.Id).FirstOrDefault();

    private static Subscription FindOwned(IEnumerable<Subscription> subs, int id) =>
        subs.FirstOrDefault(s => s.Id == id) ?? throw NotFound();

    private static SubscriptionBillingException NotFound() => new(404, "Subscription not found.");

    private static bool IsLive(Subscription? s)
    {
        if (s?.State is null) return false;
        var st = s.State;
        return !(st == SubscriptionState.Canceled || st == SubscriptionState.Expired
                 || st == SubscriptionState.FailedToCreate || st == SubscriptionState.TrialEnded);
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var cents = s.Product?.PriceInCents ?? s.ProductPriceInCents;
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = cents,
            Price = cents is { } c ? c / 100m : null,
            State = s.State?.Value,
            NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    internal static string Normalize(string username) => username.Trim().ToLowerInvariant();

    // ---- concurrency / budget ---------------------------------------------------------------

    private async Task<T> Run<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        // Reads also stop when the caller hangs up; a write runs on the budget alone so a hang-up never
        // cuts it after Maxio may have acted.
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(write ? WriteBudget : TimeSpan.FromSeconds(30));
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(504, "The billing provider did not answer in time.");
        }
    }

    private static async Task<IDisposable> Enter(string reference, CancellationToken token)
    {
        var hash = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(reference)), 0);
        var gate = Gates[hash % (uint)Gates.Length];
        await gate.WaitAsync(token);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    // ---- error translation ------------------------------------------------------------------

    /// <summary>A refusal, a transport failure or a timeout: the write may or may not have landed.</summary>
    private static bool IsSettleable(Exception ex, CancellationToken budget) =>
        ex is SdkException or InvalidOperationException && !budget.IsCancellationRequested;

    private async Task<T?> ReadAgain<T>(Exception cause, CancellationToken token, Func<Task<T?>> read) where T : class
    {
        try { return await read(); }
        catch (Exception readEx) when (readEx is not OperationCanceledException)
        {
            _logger.LogWarning(readEx, "Settle read failed after {Cause}", cause.GetType().Name);
            throw Translate(cause);
        }
    }

    private async Task<int?> ReadAgain(Exception cause, CancellationToken token, Func<Task<int?>> read)
    {
        try { return await read(); }
        catch (Exception readEx) when (readEx is not OperationCanceledException)
        {
            _logger.LogWarning(readEx, "Settle read failed after {Cause}", cause.GetType().Name);
            throw Translate(cause);
        }
    }

    private static SubscriptionBillingException Translate(Exception ex)
    {
        if (ex is SubscriptionBillingException already) return already;
        // NOTE: provider bodies never reach the caller, except a sanitized validation list.
        switch (ex)
        {
            case SdkTimeoutException:
                return new SubscriptionBillingException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                return new SubscriptionBillingException(502, "The billing provider is unreachable.", ex);
            case ResponseDeserializationException:
                return new SubscriptionBillingException(502, "The billing provider returned a response that could not be processed.", ex);
            case AuthSchemeException:
                return new SubscriptionBillingException(502, "The billing provider is unavailable.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status == 429) return new SubscriptionBillingException(503, "Temporarily unavailable, please retry shortly.", ex) { RetryAfterSeconds = 5 };
                if (status is 401 or 403) return new SubscriptionBillingException(502, "The billing provider is unavailable.", ex);
                if (status == 404) return new SubscriptionBillingException(404, "Not found.", ex);
                if (status is >= 400 and < 500) return new SubscriptionBillingException(422, RefusalMessage(ex), ex);
                return new SubscriptionBillingException(502, "The billing provider failed to process the request.", ex);
            default:
                return new SubscriptionBillingException(502, "The billing provider returned an unexpected response.", ex);
        }
    }

    private static string RefusalMessage(Exception ex)
    {
        ErrorListResponseModel? list = null;
        if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> a) a.Error.TryGetErrorListResponseModel(out list);
        else if (ex is ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> b) b.Error.TryGetErrorListResponseModel(out list);
        var first = list?.Errors?.FirstOrDefault();
        return string.IsNullOrWhiteSpace(first) ? "The billing provider refused the request." : "The billing provider refused the request: " + first;
    }
}
