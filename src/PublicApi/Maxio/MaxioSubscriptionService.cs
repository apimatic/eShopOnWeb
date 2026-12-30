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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place that talks to Maxio Advanced Billing. Maps the eShop user (JWT name) to a Maxio customer by
/// customer reference, and keeps every write convergent (find -> write -> re-find) against Maxio's own records.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    // Writes are never resent by the SDK; the application owns the resend (Converge).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, Converge converge,
        IOptions<MaxioSettings> settings, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<PlanListResult> ListPlansAsync(CancellationToken ct) =>
        Run(ct, write: false, async token =>
        {
            var (products, truncated) = await ReadOfferedProducts(token);
            return new PlanListResult(products.Select(ToPlan).ToList(), truncated);
        });

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken ct) =>
        Run(ct, write: true, async token =>
        {
            await RequireOfferedPlan(planHandle, token);

            var reference = CustomerReference(userName);
            var customer = await EnsureCustomer(userName, reference, token);
            var customerId = customer.Id ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing account has no id.");

            var key = reference + "/" + planHandle;
            var sub = await _converge.Once<Subscription>("sub:" + key,
                async t => (await ListOwned(customerId, t)).Items.FirstOrDefault(s =>
                    IsGeneration(s.Reference, key) && s.Product?.Handle == planHandle && !IsEnded(s)),
                async t =>
                {
                    // Maxio keeps subscription references unique even after cancellation, so a re-subscribe
                    // to the same plan takes the next generation of the key.
                    var generations = (await ListOwned(customerId, t)).Items.Count(s => IsGeneration(s.Reference, key));
                    var subscriptionReference = generations == 0 ? key : $"{key}#{generations + 1}";
                    var created =await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = subscriptionReference,
                                // Plans take no card: bill by invoice instead of attempting an automatic charge.
                                PaymentCollectionMethod = CollectionMethod.Remittance,
                            },
                        },
                    }, NoRetry, t);
                    return created.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Subscribe settled: subscription {SubscriptionId} on plan {Plan}", sub.Id, planHandle);
            return ToDto(sub);
        });

    public Task<SubscriptionListResult> ListMineAsync(string userName, CancellationToken ct) =>
        Run(ct, write: false, async token =>
        {
            var customer = await FindCustomer(CustomerReference(userName), token);
            if (customer?.Id is not { } customerId)
                return new SubscriptionListResult(Array.Empty<SubscriptionDto>(), false);
            var (items, truncated) = await ListOwned(customerId, token);
            return new SubscriptionListResult(items.Select(ToDto).ToList(), truncated);
        });

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct) =>
        Run(ct, write: true, async token =>
        {
            await RequireOfferedPlan(planHandle, token);
            var customerId = await RequireCustomerId(userName, token);
            await RequireOwned(customerId, subscriptionId, token);

            var sub = await _converge.Once<Subscription>("switch:" + subscriptionId,
                async t => (await ListOwned(customerId, t)).Items.FirstOrDefault(s =>
                    s.Id == subscriptionId && s.Product?.Handle == planHandle && !IsEnded(s)),
                async t =>
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                        },
                    }, NoRetry, t);
                    return migrated.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Switch settled: subscription {SubscriptionId} on plan {Plan}", subscriptionId, planHandle);
            return ToDto(sub);
        });

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct) =>
        Run(ct, write: true, async token =>
        {
            var customerId = await RequireCustomerId(userName, token);
            await RequireOwned(customerId, subscriptionId, token);

            var sub = await _converge.Once<Subscription>("cancel:" + subscriptionId,
                async t => (await ListOwned(customerId, t)).Items.FirstOrDefault(s =>
                    s.Id == subscriptionId && s.State is { } st && st == SubscriptionState.Canceled),
                async t =>
                {
                    var canceled = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                    }, NoRetry, t);
                    return canceled.Subscription ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no subscription.");
                }, token);

            _logger.LogInformation("Cancel settled: subscription {SubscriptionId}", subscriptionId);
            return ToDto(sub);
        });

    // ---------------------------------------------------------------- customer

    private static string CustomerReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer is { } c && c.Reference == reference ? c : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // the only status read as "absent"; any other status is a real error
        }
    }

    private Task<Customer> EnsureCustomer(string userName, string reference, CancellationToken ct) =>
        _converge.Once<Customer>("cust:" + reference,
            t => FindCustomer(reference, t),
            async t =>
            {
                var name = userName.Trim();
                var email = name.Contains('@') ? name : name + "@users.eshop.invalid";
                var local = email[..email.IndexOf('@')];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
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
                }, NoRetry, t);
                return created.Customer ?? throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing returned no customer.");
            }, ct);

    private async Task<int> RequireCustomerId(string userName, CancellationToken ct)
    {
        var customer = await FindCustomer(CustomerReference(userName), ct);
        return customer?.Id ?? throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---------------------------------------------------------------- reads (paged, capped)

    private async Task<(List<Product> Items, bool Truncated)> ReadOfferedProducts(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Product).Where(p => p is { Handle: not null } && p.ArchivedAt is null)!);
            if (batch.Count < PerPage) return (items, false);
        }
        return (items, true);
    }

    private async Task RequireOfferedPlan(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(SubscriptionFailure.BadRequest, "A plan handle is required.");
        var (products, truncated) = await ReadOfferedProducts(ct);
        if (products.Any(p => p.Handle == planHandle)) return;
        if (truncated)
            throw new SubscriptionException(SubscriptionFailure.Unavailable, "The plan list could not be fully read; try again later.");
        throw new SubscriptionException(SubscriptionFailure.BadRequest, "Unknown plan.");
    }

    private async Task<(List<Subscription> Items, bool Truncated)> ListOwned(int customerId, CancellationToken ct)
    {
        var items = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PerPage) return (items, false);
        }
        return (items, true);
    }

    private async Task RequireOwned(int customerId, int subscriptionId, CancellationToken ct)
    {
        var (items, _) = await ListOwned(customerId, ct); // a cap hit without a match fails closed
        if (!items.Any(s => s.Id == subscriptionId))
            throw new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.");
    }

    // ---------------------------------------------------------------- mapping

    private static bool IsGeneration(string? reference, string key) =>
        reference is not null && (reference == key || reference.StartsWith(key + "#", StringComparison.Ordinal));

    private static bool IsEnded(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    private static SubscriptionPlanDto ToPlan(Product p) => new()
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
        State = s.State?.ToString() ?? "unknown",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? 0,
        Price = (s.ProductPriceInCents ?? 0) / 100m,
        NextBillingDate = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------------------------------------------------------------- budget + error boundary

    /// <summary>
    /// One total budget per request. A read also stops when the caller hangs up; a write runs on the budget
    /// alone so a hang-up never cuts a write the provider may already be carrying out.
    /// </summary>
    private async Task<T> Run<T>(CancellationToken requestAborted, bool write, Func<CancellationToken, Task<T>> body)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested && !write)
        {
            throw; // caller went away
        }
        catch (OperationCanceledException ex)
        {
            throw new SubscriptionException(write ? SubscriptionFailure.UnknownOutcome : SubscriptionFailure.Unavailable,
                "Billing did not answer in time. Your request may still complete; check your subscriptions.", ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Refused(ex, ex.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex)
        {
            throw Refused(ex, ex.Error.TryGetErrorListResponseModel(out var l) ? string.Join("; ", l.Errors) : null);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw Refused(ex, null);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Refused(ex, null);
        }
        catch (ApiException ex) // Case B errors and ResponseDeserializationException
        {
            throw Refused(ex, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Billing connection failure");
            throw new SubscriptionException(write ? SubscriptionFailure.UnknownOutcome : SubscriptionFailure.Unavailable,
                "Billing is unavailable. Your request may still complete; check your subscriptions.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Billing credentials missing or rejected");
            throw new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unavailable.", ex);
        }
    }

    private SubscriptionException Refused(ApiException ex, string? detail)
    {
        _logger.LogWarning(ex, "Billing refused the request with HTTP {Status}", (int)ex.StatusCode);
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            return new SubscriptionException(SubscriptionFailure.UnknownOutcome, "Billing returned an unreadable answer; check your subscriptions.", ex);
        return status switch
        {
            401 or 403 => new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unavailable.", ex),
            429 => new SubscriptionException(SubscriptionFailure.Unavailable, "Billing is busy; try again shortly.", ex),
            404 => new SubscriptionException(SubscriptionFailure.NotFound, "Subscription not found.", ex),
            >= 400 and < 500 => new SubscriptionException(SubscriptionFailure.Unprocessable, detail ?? "Billing rejected the request.", ex),
            _ => new SubscriptionException(SubscriptionFailure.Upstream, "Billing is unavailable.", ex),
        };
    }
}
