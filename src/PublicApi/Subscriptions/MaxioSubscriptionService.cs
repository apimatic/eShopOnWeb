using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// The only class that talks to Maxio. Maxio is the system of record: nothing is persisted locally,
/// repeats are settled against Maxio's own records (see <see cref="Converge"/>).
/// </summary>
public sealed class MaxioSubscriptionService : ISubscriptionService
{
    public const string DEFAULT_PLAN_HANDLE = "eshop-pro";

    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Writes are owned by Converge, never resent by the SDK.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _logger = logger;
    }

    // ---------- public operations ----------

    public Task<PlanList> ListPlansAsync(CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var (plans, truncated) = await ReadOfferedPlans(t);
            return new PlanList { Plans = plans.Select(ToPlanDto).ToList(), Truncated = truncated };
        });

    public Task<SubscriptionDto> SubscribeAsync(string identity, string? planHandle, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var key = NormalizeIdentity(identity);
            var handle = string.IsNullOrWhiteSpace(planHandle) ? DEFAULT_PLAN_HANDLE : planHandle.Trim();

            await EnsureOffered(handle, t);
            var customer = await EnsureCustomer(key, t);
            var customerId = customer.Id ?? throw Unexpected("customer without id");

            var sub = await _converge.Once($"subscribe:{key}:{handle}",
                async c => (await ListLive(customerId, c)).FirstOrDefault(s => HandleOf(s) == handle),
                async c =>
                {
                    var all = await ListSubscriptions(customerId, c);
                    var n = all.Count(s => HandleOf(s) == handle);
                    try
                    {
                        var created = await _client.Subscriptions.CreateSubscription(
                            new CreateSubscriptionOperationRequest
                            {
                                Body = new CreateSubscriptionRequest
                                {
                                    Subscription = new CreateSubscription
                                    {
                                        ProductHandle = handle,
                                        CustomerId = customerId,
                                        Reference = $"eshop:{key}:{handle}:{n}",
                                        PaymentCollectionMethod = CollectionMethod.Remittance,
                                    }
                                }
                            }, NoRetry, c);
                        return created.Subscription ?? throw Unexpected("subscription missing from response");
                    }
                    catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
                    {
                        // Provider validation messages are operational detail: log them, never return them.
                        _logger.LogWarning("CreateSubscription refused ({Status}): {Errors}", (int)ex.StatusCode,
                            ex.Error.TryGetErrorListResponseModel(out var m) ? string.Join("; ", m.Errors) : "see status");
                        throw;
                    }
                }, t);

            _logger.LogInformation("Subscribe settled: subscription {SubscriptionId} plan {Plan} state {State}",
                sub.Id, handle, sub.State?.Value);
            return ToDto(sub);
        });

    public Task<SubscriptionList> ListMineAsync(string identity, CancellationToken ct) =>
        Run(false, ct, async t =>
        {
            var key = NormalizeIdentity(identity);
            var customer = await FindCustomer(key, t);
            if (customer?.Id is not int customerId) return new SubscriptionList();

            var (plans, _) = await ReadOfferedPlans(t);
            var offered = plans.Select(p => p.Handle).ToHashSet();
            var subs = (await ListSubscriptions(customerId, t))
                .Where(s => HandleOf(s) is { } h && offered.Contains(h))
                .Select(ToDto).ToList();
            // ListCustomerSubscriptions shows no paging in the SDK map; no cap is known, so Truncated stays false.
            return new SubscriptionList { Subscriptions = subs };
        });

    public Task<SubscriptionDto> SwitchAsync(string identity, int subscriptionId, string newPlanHandle, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var key = NormalizeIdentity(identity);
            if (string.IsNullOrWhiteSpace(newPlanHandle))
                throw new SubscriptionException(HttpStatusCode.UnprocessableEntity, "planHandle is required.");
            var handle = newPlanHandle.Trim();

            await EnsureOwned(key, subscriptionId, t);
            await EnsureOffered(handle, t);

            var sub = await _converge.Once($"switch:{subscriptionId}:{handle}",
                async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return current is not null && HandleOf(current) == handle && IsLive(current) ? current : null;
                },
                async c =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle }
                            }
                        }, NoRetry, c);
                    return migrated.Subscription ?? throw Unexpected("subscription missing from response");
                }, t);

            _logger.LogInformation("Switch settled: subscription {SubscriptionId} now on {Plan}", subscriptionId, handle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string identity, int subscriptionId, CancellationToken ct) =>
        Run(true, ct, async t =>
        {
            var key = NormalizeIdentity(identity);
            await EnsureOwned(key, subscriptionId, t);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var current = await ReadSubscription(subscriptionId, c);
                    return current is not null && current.State == SubscriptionState.Canceled ? current : null;
                },
                async c =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, NoRetry, c);
                    return canceled.Subscription ?? throw Unexpected("subscription missing from response");
                }, t);

            _logger.LogInformation("Cancel settled: subscription {SubscriptionId} state {State}", subscriptionId, sub.State?.Value);
            return ToDto(sub);
        });

    // ---------- helpers ----------

    /// <summary>Total budget + one translation of every provider failure into a caller-safe SubscriptionException.</summary>
    private async Task<T> Run<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> call)
    {
        // A write runs on the budget alone so a hang-up never cuts it after Maxio may have acted.
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException) { throw; }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio answered {Status}: {Message}", status, ex.Message);
            if (ex is ResponseDeserializationException)
                throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider returned a response that could not be processed.", ex);
            throw status switch
            {
                404 => new SubscriptionException(HttpStatusCode.NotFound, "Not found.", ex),
                401 or 403 => new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider unavailable.", ex),
                429 => new SubscriptionException(HttpStatusCode.ServiceUnavailable, "Billing provider temporarily unavailable.", ex),
                >= 400 and < 500 => new SubscriptionException(HttpStatusCode.UnprocessableEntity, "The billing provider rejected the request.", ex),
                _ => new SubscriptionException(HttpStatusCode.BadGateway, "Billing provider error.", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio timed out");
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(HttpStatusCode.BadGateway, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(HttpStatusCode.InternalServerError, "Billing is not configured correctly.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(HttpStatusCode.GatewayTimeout, "The billing request exceeded its time budget.");
        }
    }

    private static SubscriptionException Unexpected(string what) =>
        new(HttpStatusCode.BadGateway, $"Unexpected billing provider response: {what}.");

    /// <summary>One normaliser for both find and create of the customer reference.</summary>
    private static string NormalizeIdentity(string identity) => (identity ?? string.Empty).Trim().ToLowerInvariant();

    private async Task<(List<Product> Plans, bool Truncated)> ReadOfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage,
                }, cancellationToken: ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null)!);
            if (batch.Count < PlansPerPage) return (plans, false);
        }
        return (plans, true);
    }

    private async Task EnsureOffered(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await ReadOfferedPlans(ct);
        if (plans.Any(p => p.Handle == handle)) return;
        if (truncated)
            throw new SubscriptionException(HttpStatusCode.InternalServerError, "The plan catalog is too large to validate.");
        throw new SubscriptionException(HttpStatusCode.UnprocessableEntity, $"Plan '{handle}' is not offered.");
    }

    private async Task<Customer?> FindCustomer(string key, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: ct);
            var customer = response.Customer;
            return customer is not null && string.Equals(customer.Reference, key, StringComparison.Ordinal) ? customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomer(string key, CancellationToken ct)
    {
        MailAddress mail;
        try { mail = new MailAddress(key); }
        catch (FormatException)
        {
            throw new SubscriptionException(HttpStatusCode.BadRequest,
                "The signed-in user name is not an e-mail address, so no billing customer can be created.");
        }
        if (!string.Equals(mail.Address, key, StringComparison.Ordinal))
            throw new SubscriptionException(HttpStatusCode.BadRequest, "The signed-in user name is not a plain e-mail address.");

        return await _converge.Once($"customer:{key}",
            c => FindCustomer(key, c),
            async c =>
            {
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = mail.User,
                            LastName = "Shopper",
                            Email = key,
                            Reference = key,
                        }
                    }
                }, NoRetry, c);
                return created.Customer ?? throw Unexpected("customer missing from response");
            }, ct);
    }

    private async Task EnsureOwned(string key, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(key, ct);
        if (customer?.Id is int customerId
            && (await ListSubscriptions(customerId, ct)).Any(s => s.Id == subscriptionId))
            return;
        throw new SubscriptionException(HttpStatusCode.NotFound, "Subscription not found.");
    }

    private async Task<List<Subscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(r => r.Subscription).Where(s => s is not null).ToList()!;
    }

    private async Task<List<Subscription>> ListLive(int customerId, CancellationToken ct) =>
        (await ListSubscriptions(customerId, ct)).Where(IsLive).ToList();

    private async Task<Subscription?> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
        && s.State != SubscriptionState.FailedToCreate && s.State != SubscriptionState.Pending;

    private static string? HandleOf(Subscription s) => s.Product?.Handle;

    private static PlanDto ToPlanDto(Product p) => new()
    {
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        PriceInCents = p.PriceInCents ?? 0,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle ?? string.Empty,
        PlanName = s.Product?.Name ?? string.Empty,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        State = s.State?.Value ?? string.Empty,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };
}
