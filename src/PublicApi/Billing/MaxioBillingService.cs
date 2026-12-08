using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one boundary in front of the Maxio SDK: total deadline, error translation, ownership and claims.
/// Every public method throws <see cref="BillingException"/> for anything the app cannot carry out.
/// </summary>
public class MaxioBillingService
{
    /// <summary>Total bound for one HTTP request, covering every SDK call it makes.</summary>
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private const int PageSize = 200;
    private const string BrandPrefix = "brand-";

    // CreateProductCurrencyPrice.Price is an int; the SDK states no unit. It is sent as whole currency units
    // (the read model reports the same figure as a decimal), and the read-back below must return what was sent.
    private const decimal CurrencyUnitsPerWhole = 1m;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary

    private async Task<T> Run<T>(string operation, CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "{Operation}: unreadable Maxio response ({Status})", operation, (int)ex.StatusCode);
            throw new BillingException(502, "Billing returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("{Operation}: Maxio answered {Status}", operation, (int)ex.StatusCode);
            throw FromStatus((int)ex.StatusCode, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio timed out", operation);
            throw new BillingException(504, "Billing did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio unreachable", operation);
            throw new BillingException(502, "Billing is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "{Operation}: Maxio credentials missing or unusable", operation);
            throw new BillingException(502, "Billing is not available.");
        }
    }

    private static BillingException FromStatus(int status, string? detail)
    {
        string suffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
        return status switch
        {
            404 => new BillingException(404, $"Not found at the billing system{suffix}"),
            401 or 403 => new BillingException(502, "Billing is not available."),
            429 => new BillingException(503, "Billing is busy, try again shortly."),
            >= 400 and < 500 => new BillingException(status, $"The billing system refused the request{suffix}"),
            _ => new BillingException(502, "The billing system failed to process the request.")
        };
    }

    /// <summary>Typed-error (Case A) call: surfaces the billing system's own reason.</summary>
    private static async Task<T> CallA<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw FromStatus((int)ex.StatusCode, describe(ex.Error));
        }
    }

    private static string? Reasons(ErrorListResponse1? list) =>
        list is null ? null : string.Join("; ", list.Errors);

    private static string? Reasons(ErrorArrayMapResponse1? map) =>
        map?.Errors is null ? null : string.Join("; ", map.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static CancellationToken SettleToken() => new CancellationTokenSource(SettleBudget).Token;

    // ---------------------------------------------------------------- claims

    private sealed class Claim : IAsyncDisposable
    {
        private readonly MaxioBillingService _owner;
        private readonly string _key;
        public bool Keep { get; set; }

        public Claim(MaxioBillingService owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        public async ValueTask DisposeAsync()
        {
            if (Keep) return;
            try
            {
                await _owner.DeleteClaim(_key, null);
            }
            catch (Exception ex)
            {
                _owner._logger.LogWarning(ex, "Could not release claim {Key}", _key);
            }
        }
    }

    private async Task DeleteClaim(string key, DateTimeOffset? onlyClaimedAt)
    {
        var rows = await _db.MaxioClaims
            .Where(c => c.Key == key && (onlyClaimedAt == null || c.ClaimedAt == onlyClaimedAt))
            .ToListAsync();
        _db.MaxioClaims.RemoveRange(rows);
        await _db.SaveChangesAsync();
    }

    /// <summary>Claim first (insert refused by the primary key), then the SDK call, then release.</summary>
    private async Task<Claim> TakeClaim(string key, string conflictMessage, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioClaim(key, DateTimeOffset.UtcNow);
            _db.MaxioClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Claim {Key} taken", key);
                return new Claim(this, key);
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is not null && DateTimeOffset.UtcNow - existing.ClaimedAt > ClaimStaleAfter)
                {
                    // The owner never released it (crash or unknown outcome); the live-state checks and
                    // re-reads before each write settle what it left behind, so take it over.
                    _logger.LogWarning("Taking over stale claim {Key}", key);
                    await DeleteClaim(key, existing.ClaimedAt);
                    continue;
                }
                throw new BillingException(409, conflictMessage);
            }
        }
        throw new BillingException(409, conflictMessage);
    }

    // ---------------------------------------------------------------- plans

    private async Task<List<MaxioProduct>> ListOfferedProducts(CancellationToken ct)
    {
        var all = new List<MaxioProduct>();
        for (int page = 1; ; page++)
        {
            var items = await _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize },
                cancellationToken: ct);
            all.AddRange(items.Select(i => i.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (items.Count < PageSize) break;
        }
        return all;
    }

    private static PlanDto ToPlan(MaxioProduct p)
    {
        int? brandId = null;
        string? handle = p.ProductFamily?.Handle;
        if (handle is not null && handle.StartsWith(BrandPrefix, StringComparison.Ordinal) &&
            int.TryParse(handle.AsSpan(BrandPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            brandId = id;
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Name = p.Name ?? "",
            Handle = p.Handle ?? "",
            Description = p.Description,
            MonthlyPrice = p.PriceInCents is null ? null : p.PriceInCents.Value / 100m,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.Value,
            BrandId = brandId,
            Brand = brandId is null ? null : p.ProductFamily?.Name
        };
    }

    public Task<List<PlanDto>> ListPlans(CancellationToken requestAborted) =>
        Run("ListPlans", requestAborted, async ct => (await ListOfferedProducts(ct)).Select(ToPlan).ToList());

    // ---------------------------------------------------------------- customers & ownership

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string reference, CancellationToken ct)
    {
        var existing = await FindCustomerId(reference, ct);
        if (existing is not null) return existing.Value;

        string local = reference.Split('@')[0];
        if (string.IsNullOrWhiteSpace(local)) local = "shopper";
        var request = new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = local,
                    LastName = local,
                    Email = reference.Contains('@') ? reference : $"{reference}@example.invalid",
                    Reference = reference
                }
            }
        };
        try
        {
            var created = await CallA<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(request, NoRetry, ct), _ => null);
            return created.Customer.Id ?? throw new BillingException(502, "Billing returned a customer without an id.");
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: settle by re-reading with the reference we sent.
            var settled = await FindCustomerId(reference, SettleToken());
            if (settled is not null) return settled.Value;
            throw new BillingException(502, "Billing did not confirm the customer; try again.");
        }
    }

    private async Task<List<MaxioSubscription>> CustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);
        return list.Select(s => s.Subscription).Where(s => s is not null).ToList()!;
    }

    /// <summary>The caller's own subscription, or 404. Identity is the JWT name, never the request.</summary>
    private async Task<MaxioSubscription> OwnedSubscription(string reference, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerId(reference, ct);
        if (customerId is null || !(await CustomerSubscriptions(customerId.Value, ct)).Any(s => s.Id == subscriptionId))
            throw new BillingException(404, "No such subscription.");
        return await ReadSub(subscriptionId, ct);
    }

    private async Task<MaxioSubscription> ReadSub(int subscriptionId, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
            cancellationToken: ct);
        return r.Subscription;
    }

    // ---------------------------------------------------------------- subscribe

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired &&
        s != SubscriptionState.FailedToCreate;

    public Task<SubscriptionDto> Subscribe(string reference, string? planHandle, CancellationToken requestAborted) =>
        Run("Subscribe", requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => p.Handle == planHandle)
                       ?? throw new BillingException(404, $"Plan '{planHandle}' is not offered.");

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            CollectionMethod method = site.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                _ => throw new BillingException(502, "Billing did not say how invoices are collected.")
            };

            await using var claim = await TakeClaim($"subscribe:{reference}:{plan.Handle}",
                "A subscription request for this plan is already in progress.", ct);

            int customerId = await EnsureCustomer(reference, ct);
            if ((await CustomerSubscriptions(customerId, ct)).Any(s => s.Product?.Handle == plan.Handle && IsLive(s.State)))
                throw new BillingException(409, "You already have a live subscription to this plan.");

            var started = DateTimeOffset.UtcNow.AddMinutes(-1);
            var request = new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method
                    }
                }
            };
            MaxioSubscription created;
            try
            {
                created = (await CallA<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(request, NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null)).Subscription;
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: settle by listing the customer's subscriptions.
                MaxioSubscription? found = null;
                try
                {
                    found = (await CustomerSubscriptions(customerId, SettleToken()))
                        .FirstOrDefault(s => s.Product?.Handle == plan.Handle && s.CreatedAt >= started);
                }
                catch (Exception ex) when (ex is SdkException)
                {
                }
                if (found is null)
                {
                    claim.Keep = true;
                    throw new BillingException(502, "Billing did not confirm the subscription; check your subscriptions before retrying.");
                }
                created = found;
            }
            _logger.LogInformation("Subscribed {Reference} to {Plan} as {Subscription}", reference, plan.Handle, created.Id);
            return await Describe(created, ct);
        });

    // ---------------------------------------------------------------- subscription page

    private async Task<SubscriptionDto> Describe(MaxioSubscription s, CancellationToken ct, string? message = null)
    {
        var full = s.BalanceInCents is null ? await ReadSub(s.Id!.Value, ct) : s;
        return new SubscriptionDto
        {
            Id = full.Id ?? 0,
            State = full.State?.Value,
            PlanHandle = full.Product?.Handle,
            PlanName = full.Product?.Name,
            Paid = await IsPaid(full, ct),
            BalanceDue = full.BalanceInCents is null ? null : full.BalanceInCents.Value / 100m,
            NextBillingAt = full.NextAssessmentAt,
            Message = message
        };
    }

    /// <summary>True only when nothing is owed: balance is zero, state is not delinquent, no open invoice has a due amount.</summary>
    private async Task<bool> IsPaid(MaxioSubscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Billing did not report the balance of this subscription.");
        if (s.BalanceInCents.Value > 0) return false;
        if (s.State == SubscriptionState.Canceled) return true; // its invoices are canceled; the balance decides
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid ||
            s.State == SubscriptionState.SoftFailure) return false;

        for (int page = 1; ; page++)
        {
            var r = await _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize
            }, cancellationToken: ct);
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            if (r.Invoices.Count < PageSize) return true;
        }
    }

    public Task<SubscriptionDto> GetSubscription(string reference, int subscriptionId, CancellationToken requestAborted) =>
        Run("GetSubscription", requestAborted, async ct =>
            await Describe(await OwnedSubscription(reference, subscriptionId, ct), ct));

    // ---------------------------------------------------------------- state changes

    private Task<SubscriptionDto> StateChange(string op, string reference, int subscriptionId,
        CancellationToken requestAborted, Func<MaxioSubscription, CancellationToken, Task<string?>> change)
        => Run(op, requestAborted, async ct =>
        {
            var current = await OwnedSubscription(reference, subscriptionId, ct);
            await using var claim = await TakeClaim($"sub:{subscriptionId}",
                "Another change to this subscription is in progress.", ct);
            var message = await change(current, ct);
            var after = await ReadSub(subscriptionId, ct);
            _logger.LogInformation("{Operation} {Subscription} -> {State}", op, subscriptionId, after.State?.Value);
            return await Describe(after, ct, message);
        });

    /// <summary>
    /// After a lost connection on a write the outcome is unknown: re-read the subscription and accept the
    /// write if it reached the intended state, otherwise say the outcome is unconfirmed.
    /// </summary>
    private async Task Confirm(int subscriptionId, Func<MaxioSubscription, bool> reached)
    {
        bool done;
        try
        {
            done = reached(await ReadSub(subscriptionId, SettleToken()));
        }
        catch (SdkException)
        {
            done = false;
        }
        if (!done)
            throw new BillingException(502,
                "Billing did not confirm the change; check the subscription before trying again.");
    }

    public Task<SubscriptionDto> Pause(string reference, int id, CancellationToken ct) =>
        StateChange("Pause", reference, id, ct, async (cur, token) =>
        {
            if (cur.State != SubscriptionState.Active && cur.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"A subscription in state '{cur.State?.Value}' cannot be paused.");
            if (cur.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
            try
            {
                await CallA<SubscriptionResponse, PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id },
                        NoRetry, token),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
            }
            catch (SdkConnectionException) { await Confirm(id, s => s.State == SubscriptionState.OnHold); }
            return null;
        });

    public Task<SubscriptionDto> Resume(string reference, int id, CancellationToken ct) =>
        StateChange("Resume", reference, id, ct, async (cur, token) =>
        {
            if (cur.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"Only a paused subscription can be resumed (state is '{cur.State?.Value}').");
            try
            {
                await CallA<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id },
                        NoRetry, token),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
            }
            catch (SdkConnectionException) { await Confirm(id, s => s.State != SubscriptionState.OnHold); }
            return "Resuming after the renewal date bills immediately.";
        });

    public Task<SubscriptionDto> Cancel(string reference, int id, CancellationToken ct) =>
        StateChange("Cancel", reference, id, ct, async (cur, token) =>
        {
            if (cur.State == SubscriptionState.Canceled)
                throw new BillingException(409, "The subscription is already canceled.");
            try
            {
                await CallA<SubscriptionResponse, CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id },
                        NoRetry, token),
                    e => null);
            }
            catch (SdkConnectionException) { await Confirm(id, s => s.State == SubscriptionState.Canceled); }
            return null;
        });

    private Task Reactivate(int id, CancellationToken token) =>
        CallA<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest
                    {
                        // Restarting must not forgive what the shopper owes.
                        PreserveBalance = true,
                        Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true)
                    }
                }, NoRetry, token),
            e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);

    public Task<SubscriptionDto> Restart(string reference, int id, CancellationToken ct) =>
        StateChange("Restart", reference, id, ct, async (cur, token) =>
        {
            if (cur.State != SubscriptionState.Canceled)
                throw new BillingException(409, $"Only a canceled subscription can be restarted (state is '{cur.State?.Value}').");
            try
            {
                await Reactivate(id, token);
            }
            catch (SdkConnectionException) { await Confirm(id, s => s.State != SubscriptionState.Canceled); }
            return null;
        });

    public Task<SubscriptionDto> SwitchPlan(string reference, int id, string? planHandle, CancellationToken ct) =>
        StateChange("Switch", reference, id, ct, async (cur, token) =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var target = (await ListOfferedProducts(token)).FirstOrDefault(p => p.Handle == planHandle)
                         ?? throw new BillingException(404, $"Plan '{planHandle}' is not offered.");
            if (cur.Product?.Handle == target.Handle)
                throw new BillingException(409, "The subscription is already on this plan.");

            string? message = null;
            var state = cur.State;
            if (state == SubscriptionState.Canceled || state == SubscriptionState.Unpaid || state == SubscriptionState.TrialEnded)
            {
                try
                {
                    await Reactivate(id, token);
                }
                catch (SdkConnectionException) { await Confirm(id, s => s.State != state); }
                message = "The subscription was restarted before switching plans.";
            }
            else if (state != SubscriptionState.Active && state != SubscriptionState.Trialing)
            {
                throw new BillingException(409,
                    $"A subscription in state '{state?.Value}' cannot be switched; resume or settle it first.");
            }

            try
            {
                await CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = target.Handle,
                                    PreservePeriod = true
                                }
                            }
                        }, NoRetry, token),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
            }
            catch (SdkConnectionException) { await Confirm(id, s => s.Product?.Handle == target.Handle); }
            catch (BillingException ex) when (message is not null)
            {
                throw new BillingException(ex.StatusCode,
                    $"The subscription was restarted but the plan switch failed: {ex.Message}");
            }
            return message;
        });

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageForDay(string reference, int subscriptionId, string? date, CancellationToken requestAborted) =>
        Run("Usage", requestAborted, async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
            await OwnedSubscription(reference, subscriptionId, ct);

            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct);

            // The site's time zone is not readable through the SDK, so ask for a wider window and
            // keep what falls on the requested calendar day (created_at carries the site's own offset).
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var result = new UsageResponse { SubscriptionId = subscriptionId, Date = date! };

            foreach (var c in components.Select(x => x.Component)
                         .Where(x => x?.ComponentId is not null && x.Kind == ComponentKind.MeteredComponent))
            {
                var dto = new ComponentUsageDto { ComponentId = c!.ComponentId!.Value, Name = c.Name, UnitName = c.UnitName };
                for (int page = 1; ; page++)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(
                        new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = subscriptionId,
                            ComponentId = c.ComponentId.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = PageSize
                        }, cancellationToken: ct);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                        decimal qty = 0;
                        if (u.Quantity is { } q)
                        {
                            if (q.TryGetInt(out var qi)) qty = qi;
                            else if (q.TryGetString(out var qs) &&
                                     !decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out qty))
                                throw new BillingException(502, "Billing reported a usage quantity that could not be read.");
                        }
                        dto.Usages.Add(new UsageEntryDto { Id = u.Id, RecordedAt = at, Quantity = qty, Memo = u.Memo });
                        dto.Total += qty;
                    }
                    if (usages.Count < PageSize) break;
                }
                result.Components.Add(dto);
            }
            return result;
        });

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : (s.Length > 60 ? s[..60].TrimEnd('-') : s);
    }

    private async Task<int> EnsureBrandFamily(CatalogBrand brand, CancellationToken ct)
    {
        string handle = $"{BrandPrefix}{brand.Id}";
        async Task<int?> Find()
        {
            var families = await _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }
        var found = await Find();
        if (found is not null) return found.Value;
        try
        {
            var created = await CallA<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                        }
                    }, NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
            return created.ProductFamily.Id ?? throw new BillingException(502, "Billing returned a brand without an id.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || ex is BillingException { StatusCode: 422 })
        {
            // Unknown outcome or a concurrent create: the handle is unique, so look it up.
            var again = await Find();
            if (again is not null) return again.Value;
            throw;
        }
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken requestAborted) =>
        Run("CreatePlan", requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
            if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
                throw new BillingException(400, "monthlyPrice must be zero or more with at most two decimals.");
            if (brandId is null) throw new BillingException(400, "brandId is required.");
            var brand = await _brands.GetByIdAsync(brandId.Value, ct)
                        ?? throw new BillingException(404, $"Brand {brandId} is not in the catalog.");

            string handle = $"{BrandPrefix}{brand.Id}-{Slug(name)}";
            await using var claim = await TakeClaim($"plan:{handle}", "This plan is already being created.", ct);

            int familyId = await EnsureBrandFamily(brand, ct);
            var request = new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        Handle = handle,
                        PriceInCents = (long)(monthlyPrice.Value * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            };
            MaxioProduct product;
            try
            {
                product = (await CallA<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(request, NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null)).Product;
            }
            catch (SdkConnectionException)
            {
                try
                {
                    product = (await _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle },
                        cancellationToken: SettleToken())).Product;
                }
                catch (Exception ex) when (ex is SdkException)
                {
                    claim.Keep = true;
                    throw new BillingException(502, "Billing did not confirm the plan; check the plans list before retrying.");
                }
            }
            _logger.LogInformation("Created plan {Handle} ({Id})", handle, product.Id);
            return ToPlan(product);
        });

    private async Task<ProductPricePoint> ReadDefaultPricePoint(int planId, int pricePointId, CancellationToken ct) =>
        (await _client.ProductPricePoints.ReadProductPricePoint(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct)).PricePoint;

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted) =>
        Run("AddCurrencyPrice", requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
                throw new BillingException(400, "currency must be a three-letter ISO code.");
            currency = currency.Trim().ToUpperInvariant();
            if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
            decimal units = price.Value * CurrencyUnitsPerWhole;
            if (units != decimal.Truncate(units) || units > int.MaxValue)
                throw new BillingException(400, "price must be a whole number of currency units.");

            var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => p.Id == planId)
                       ?? throw new BillingException(404, $"Plan {planId} is not offered.");
            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, $"{currency} is the shop's primary currency; set the plan price instead.");
            if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is not a currency enabled for this shop.");

            int pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
            var point = await ReadDefaultPricePoint(planId, pricePointId, ct);
            if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(409, "This plan has a trial or initial charge; it needs more than one price per currency.");
            if (point.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
                throw new BillingException(409, $"The plan already has a price in {currency}.");

            await using var claim = await TakeClaim($"currency:{planId}:{currency}",
                "This currency price is already being added.", ct);

            var request = new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice { Currency = currency, Price = (int)units, Role = CurrencyPriceRole.Baseline }
                    }
                }
            };
            try
            {
                await CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(request, NoRetry, ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? Reasons(m) : null);
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: the read-back below settles it.
            }

            var back = (await ReadDefaultPricePoint(planId, pricePointId, ct)).CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (back?.Price is null)
            {
                claim.Keep = true;
                throw new BillingException(502, "Billing did not confirm the currency price; check the plan before retrying.");
            }
            if ((decimal)back.Price.Value != units / CurrencyUnitsPerWhole)
            {
                _logger.LogError("Currency price read back as {Actual} after sending {Sent} for plan {Plan}",
                    back.Price.Value, units, planId);
                throw new BillingException(502,
                    $"Billing stored a different currency price ({back.Price.Value}) than the one requested ({price}).");
            }
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = currency,
                Price = (decimal)back.Price.Value,
                FormattedPrice = back.FormattedPrice
            };
        });

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int subscriptionId, string? date, CancellationToken requestAborted) =>
        Run("NextBillingDate", requestAborted, async ct =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

            var cur = await ReadSub(subscriptionId, ct);
            if (cur.State != SubscriptionState.Active && cur.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"The billing date of a subscription in state '{cur.State?.Value}' cannot be changed.");
            if (cur.SnapDay is not null)
                throw new BillingException(409, "This subscription bills on a calendar day (snap day); its billing date cannot be set to an arbitrary date.");
            var anchor = cur.NextAssessmentAt ?? throw new BillingException(502, "Billing did not report the current billing date.");
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new BillingException(400, "The next billing date must be in the future.");

            // Keep the time of day and offset the subscription already bills at.
            var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(anchor.TimeOfDay)), anchor.Offset);

            await using var claim = await TakeClaim($"sub:{subscriptionId}",
                "Another change to this subscription is in progress.", ct);
            try
            {
                await CallA<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { NextBillingAt = target }
                            }
                        }, NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: the read-back below settles it.
            }

            var after = await ReadSub(subscriptionId, ct);
            bool moved = after.NextAssessmentAt is { } na && DateOnly.FromDateTime(na.DateTime) == day &&
                         after.CurrentPeriodEndsAt is { } pe && DateOnly.FromDateTime(pe.DateTime) == day;
            if (!moved)
                throw new BillingException(409, "Billing accepted the request but the next billing date did not move to the requested date.");
            return await Describe(after, ct);
        });
}
