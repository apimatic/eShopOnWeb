using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio Advanced Billing is the system of record. Every write converges on a find-by-key against Maxio
/// (see <see cref="Converge"/>), so a repeat, a race or a dropped connection yields one record and the success for every caller.
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly SemaphoreSlim _concurrency = new(4, 4);

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    private static string CustomerKey(SubscriptionUser u) => "eshop-user:" + u.Id;

    // ---------- public operations ----------

    public Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Run("list-plans", false, ct, async t =>
        {
            var products = await LoadPlansAsync(t);
            return (IReadOnlyList<PlanDto>)products.Select(ToPlan).ToList();
        });

    public Task<SubscriptionDto> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken ct) =>
        Run("subscribe", true, ct, async t =>
        {
            await RequireOfferedPlanAsync(planHandle, t);
            var customer = await EnsureCustomerAsync(user, t);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");
            var key = CustomerKey(user);

            async Task<Subscription?> Find(CancellationToken c) =>
                (await ListCustomerSubscriptionsAsync(customerId, c))
                    .FirstOrDefault(s => IsLive(s) && s.Product?.Handle == planHandle);

            var sub = await _converge.Once($"sub:{key}:{planHandle}", Find, async c =>
            {
                try
                {
                    var res = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerReference = key,
                                Reference = $"eshop-sub:{user.Id}:{planHandle}",
                                // plans take no card: bill by invoice instead of auto-charging a payment profile
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            }
                        }
                    }, cancellationToken: c);
                    return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
                {
                    LogRefusal("create-subscription", ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
                    throw;
                }
            }, t);

            if (sub.State != SubscriptionState.Active)
                _logger.LogWarning("Subscription {Id} for plan {Plan} is in state {State}, not active", sub.Id, planHandle, sub.State);
            return ToDto(sub);
        });

    public Task<IReadOnlyList<SubscriptionDto>> ListForUserAsync(SubscriptionUser user, CancellationToken ct) =>
        Run("my-subscriptions", false, ct, async t =>
        {
            var customer = await FindCustomerAsync(CustomerKey(user), t);
            if (customer?.Id is not int id) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await ListCustomerSubscriptionsAsync(id, t);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        });

    public Task<SubscriptionDto> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run("switch", true, ct, async t =>
        {
            await RequireOwnedAsync(user, subscriptionId, t);
            await RequireOfferedPlanAsync(planHandle, t);

            var sub = await _converge.Once($"switch:{subscriptionId}:{planHandle}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && IsLive(s) && s.Product?.Handle == planHandle ? s : null;
                },
                async c =>
                {
                    try
                    {
                        var res = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, cancellationToken: c);
                    return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                    }
                    catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
                    {
                        LogRefusal("migrate-subscription-product", ex.StatusCode, ex.Error.TryGetErrorListResponseModel(out var m) ? m.Errors : null);
                        throw;
                    }
                }, t);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken ct) =>
        Run("cancel", true, ct, async t =>
        {
            await RequireOwnedAsync(user, subscriptionId, t);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var s = await ReadSubscriptionAsync(subscriptionId, c);
                    return s is not null && s.State == SubscriptionState.Canceled ? s : null;
                },
                async c =>
                {
                    var res = await _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = subscriptionId
                        }, cancellationToken: c);
                    return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }, t);
            return ToDto(sub);
        });

    private void LogRefusal(string op, System.Net.HttpStatusCode status, IReadOnlyList<string>? errors) =>
        _logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {Errors}", op, (int)status, errors is null ? "(no detail)" : string.Join("; ", errors));

    // ---------- Maxio reads ----------

    private async Task<List<Product>> LoadPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PerPage) return all;
        }
        // never hand back a partial list that would be used as the allowed-handle set
        throw new SubscriptionException(502, "Plan catalog is too large to read completely.");
    }

    private async Task RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(422, "A plan handle is required.");
        var plans = await LoadPlansAsync(ct);
        if (!plans.Any(p => p.Handle == planHandle))
            throw new SubscriptionException(422, "Unknown subscription plan.");
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var res = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return res.Customer.Reference == reference ? res.Customer : null;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomerAsync(SubscriptionUser user, CancellationToken ct)
    {
        var key = CustomerKey(user);
        var (first, last) = NamesFromEmail(user.Email);
        return _converge.Once($"customer:{key}", c => FindCustomerAsync(key, c), async c =>
        {
            var res = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = last,
                            Email = user.Email,
                            Reference = key,
                        }
                    }
                }, cancellationToken: c);
            return res.Customer;
        }, ct);
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(
                new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest
                {
                    CustomerId = customerId,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Subscription).OfType<Subscription>());
            if (batch.Count < PerPage) return all;
        }
        throw new SubscriptionException(502, "Subscription list is too large to read completely.");
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var res = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct);
            return res.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Not found and not yours are indistinguishable (404).</summary>
    private async Task RequireOwnedAsync(SubscriptionUser user, int id, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        if (s?.Customer?.Reference != CustomerKey(user))
            throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------- helpers ----------

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.TrialEnded;

    private static PlanDto ToPlan(Product p) => new()
    {
        Handle = p.Handle!,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.Product?.PriceInCents ?? 0,
        Price = (s.Product?.PriceInCents ?? 0) / 100m,
        State = s.State?.Value,
        NextBillingDate = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    private static (string First, string Last) NamesFromEmail(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (email, email);
        var first = parts[0];
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : parts[0];
        return (first, last);
    }

    /// <summary>The one boundary translating SDK failures to caller-safe statuses; applies the call budget.</summary>
    private async Task<T> Run<T>(string op, bool isWrite, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        // a read honours the caller hanging up; a write runs on the budget alone so a hang-up never cuts it mid-flight
        using var cts = isWrite
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await _concurrency.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new SubscriptionException(503, "Billing is busy, try again.");
        }
        try
        {
            var result = await body(cts.Token);
            _logger.LogInformation("Maxio {Operation} ok in {Elapsed} ms", op, sw.ElapsedMilliseconds);
            return result;
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning(ex, "Maxio {Operation} failed with HTTP {Status}", op, status);
            throw status switch
            {
                >= 200 and < 300 => new SubscriptionException(502, "Billing provider returned an unreadable response.", ex),
                401 or 403 => new SubscriptionException(502, "Billing provider unavailable.", ex),
                429 => new SubscriptionException(503, "Billing temporarily unavailable.", ex),
                404 => new SubscriptionException(404, "Not found.", ex),
                >= 400 and < 500 => new SubscriptionException(422, "The billing provider rejected the request.", ex),
                _ => new SubscriptionException(502, "Billing provider unavailable.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", op);
            throw new SubscriptionException(504, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} unreachable", op);
            throw new SubscriptionException(503, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new SubscriptionException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested || isWrite)
        {
            throw new SubscriptionException(504, "Billing provider did not answer in time.");
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
