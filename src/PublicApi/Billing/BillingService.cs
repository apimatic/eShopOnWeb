using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing features. Maxio is the system of record: ownership, state, price and usage
/// are read from it on every request. Every refusal is a <see cref="BillingException"/> carrying a 4xx/5xx and a reason.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IServiceScopeFactory _scopes;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IServiceScopeFactory scopes,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _maxio = maxio;
        _db = db;
        _scopes = scopes;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- budget + error translation

    /// <summary>Runs one feature under the 30 s total budget and translates every failure to a BillingException.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing system did not answer in time.");
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = Describe(ex);
                _log.LogWarning("Maxio refused {Method} with {Status}: {Detail}", api.Method, status, detail);
                if (status == 404) return new BillingException(404, detail ?? "Not found at the billing system.", ex);
                if (status is 401 or 403) return new BillingException(502, "The billing system rejected this application's credentials.", ex);
                if (status == 429 || status == 503) return new BillingException(503, "The billing system is temporarily unavailable.", ex);
                if (status >= 500) return new BillingException(502, "The billing system failed to process the request.", ex);
                if (ex is ResponseDeserializationException) return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
                return new BillingException(422, detail ?? "The billing system rejected the request.", ex);
            case SdkTimeoutException:
                _log.LogError(ex, "Maxio timeout");
                return new BillingException(503, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _log.LogError(ex, "Maxio unreachable");
                return new BillingException(503, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _log.LogError(ex, "Maxio credentials missing");
                return new BillingException(502, "The billing system credentials are not usable.", ex);
            default:
                _log.LogError(ex, "Unexpected billing failure");
                return new BillingException(500, "Unexpected billing failure.", ex);
        }
    }

    private static string? Join(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    private static string? Describe(Exception ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b1) ? Join(b1.Errors) : null;
                case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b2) ? Join(b2.Errors) : null;
                case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b3) ? Join(b3.Errors) : null;
                case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b4) ? Join(b4.Errors) : null;
                case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b5) ? Join(b5.Errors) : null;
                case ApiException<MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var b6) ? Join(b6.Errors) : null;
                case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var b7) ? Join(b7.Errors) : null;
                case ApiException<RawError> e: return null;
                default: return null;
            }
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- claims (insert-or-fail, in the catalog DB)

    private async Task<bool> TryInsertClaim(string key, string? result, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.BillingClaims.Add(new BillingClaim { Key = key, Result = result, CreatedUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false; // the primary key refused the second claim
        }
    }

    private async Task<BillingClaim?> ReadClaim(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    private async Task SetClaimResult(string key, string result, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row != null)
        {
            row.Result = result;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task ReleaseClaim(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row != null)
        {
            db.BillingClaims.Remove(row);
            try { await db.SaveChangesAsync(); } catch (DbUpdateException) { /* already gone */ }
        }
    }

    // ---------------------------------------------------------------- shared reads

    private static string UserName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? throw new BillingException(401, "The token carries no user name.") : name;

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
                   ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    /// <summary>The subscription, only when it belongs to the caller; others answer 404 exactly like a missing one.</summary>
    private async Task<Subscription> Owned(int id, string? userName, CancellationToken ct)
    {
        var user = UserName(userName);
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(SubscriptionState? s, SubscriptionState target) => s != null && s == target;

    private async Task<Site> ReadSite(CancellationToken ct) =>
        (await _maxio.Sites.ReadSite(cancellationToken: ct)).Site ?? throw new BillingException(502, "The billing system returned no site.");

    private async Task<BillingPlan> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == handle && p.MaxioProductId != null, ct);
        if (plan == null) throw new BillingException(422, $"Plan '{handle}' is not offered.");
        try
        {
            var product = (await _maxio.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
            if (product == null || product.ArchivedAt != null) throw new BillingException(422, $"Plan '{handle}' is not offered.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(422, $"Plan '{handle}' is not offered.");
        }
        return plan;
    }

    // ---------------------------------------------------------------- 1. plans

    public Task<PlansResponse> ListPlans(CancellationToken requestAborted) => RunAsync(async ct =>
    {
        var local = await _db.BillingPlans.AsNoTracking().Where(p => p.MaxioProductId != null).ToListAsync(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);
        var products = new Dictionary<int, Product>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _maxio.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct);
            foreach (var p in batch)
                if (p.Product?.Id is int id) products[id] = p.Product;
            if (batch.Count < 200) { truncated = false; break; }
        }
        var site = local.Count > 0 ? await ReadSite(ct) : null;
        var plans = new List<PlanDto>();
        foreach (var l in local)
        {
            if (!products.TryGetValue(l.MaxioProductId!.Value, out var prod) || prod.ArchivedAt != null) continue;
            plans.Add(new PlanDto(l.Id, l.Handle, prod.Name ?? l.Name, brands.GetValueOrDefault(l.CatalogBrandId), l.CatalogBrandId,
                (prod.PriceInCents ?? 0) / 100m, site?.Currency, $"{prod.Interval} {prod.IntervalUnit}"));
        }
        return new PlansResponse(plans, truncated);
    }, requestAborted);

    // ---------------------------------------------------------------- 2. subscribe

    public Task<SubscriptionDto> Subscribe(string? userName, SubscribeRequest req, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        var user = UserName(userName);
        var plan = await OfferedPlan(req.PlanHandle, ct);
        var key = $"sub:{user}:{plan.Handle}";
        var deadline = DateTime.UtcNow + Budget;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var reference = "eshop-" + Guid.NewGuid().ToString("N");
            if (await TryInsertClaim(key, "pending:" + reference, ct))
            {
                try
                {
                    var sub = await CreateSubscriptionForUser(user, plan, req.Currency, reference, ct);
                    await SetClaimResult(key, "sub:" + sub.Id, ct);
                    return await ToDto(sub, ct);
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: settle by looking the subscription up by the reference we sent.
                    var found = await FindByReference(reference, ct);
                    if (found?.Id is int fid)
                    {
                        await SetClaimResult(key, "sub:" + fid, ct);
                        return await ToDto(found, ct);
                    }
                    await ReleaseClaim(key);
                    throw new BillingException(503, "The billing system did not confirm the subscription; please try again.");
                }
                catch
                {
                    await ReleaseClaim(key); // refused: free the key for the next request
                    throw;
                }
            }

            // Someone else holds (or held) the claim: wait for its result and return it as our own success.
            var claim = await ReadClaim(key, ct);
            if (claim == null) continue; // released: proceed ourselves
            if (claim.Result != null && claim.Result.StartsWith("sub:", StringComparison.Ordinal))
            {
                var existing = await ReadSub(int.Parse(claim.Result[4..], CultureInfo.InvariantCulture), ct);
                if (existing.State == SubscriptionState.Canceled || existing.State == SubscriptionState.Expired || existing.State == SubscriptionState.FailedToCreate)
                    await ReleaseClaim(key); // the earlier subscription ended: a new subscribe is a new intent
                else
                    return await ToDto(existing, ct);
                continue;
            }
            if (claim.Result != null && claim.Result.StartsWith("pending:", StringComparison.Ordinal)
                && DateTime.UtcNow - claim.CreatedUtc > TimeSpan.FromSeconds(20))
            {
                var found = await FindByReference(claim.Result[8..], ct);
                if (found?.Id is int fid) await SetClaimResult(key, "sub:" + fid, ct);
                else await ReleaseClaim(key);
                continue;
            }
            if (DateTime.UtcNow - claim.CreatedUtc > StaleClaim) { await ReleaseClaim(key); continue; }
            if (DateTime.UtcNow > deadline) throw new BillingException(503, "A subscription to this plan is still being created.");
            await Task.Delay(250, ct);
        }
    }, requestAborted);

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.FindSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> CreateSubscriptionForUser(string user, BillingPlan plan, string? currency, string reference, CancellationToken ct)
    {
        var customerId = await EnsureCustomer(user, ct);
        var site = await ReadSite(ct);
        string? cur = null;
        if (!string.IsNullOrWhiteSpace(currency) && !string.Equals(currency, site.Currency, StringComparison.OrdinalIgnoreCase))
        {
            cur = currency.Trim().ToUpperInvariant();
            var priced = await PricedCurrencies(plan, ct);
            if (!priced.Contains(cur)) throw new BillingException(422, $"Plan '{plan.Handle}' has no price in {cur}.");
        }
        var request = new CreateSubscription
        {
            ProductHandle = plan.Handle,
            CustomerId = customerId,
            Reference = reference,
            // No card is collected: the shopper is invoiced (remittance on Relationship Invoicing sites, invoice otherwise).
            PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
            Currency = cur,
        };
        var created = await _maxio.Subscriptions.CreateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = request } }, cancellationToken: ct);
        _log.LogInformation("Created Maxio subscription {Id} for plan {Plan}", created.Subscription?.Id, plan.Handle);
        return created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<HashSet<string>> PricedCurrencies(BillingPlan plan, CancellationToken ct)
    {
        var pp = await ReadDefaultPricePoint(plan, ct);
        return (pp.CurrencyPrices ?? []).Select(c => (c.Currency ?? "").ToUpperInvariant()).ToHashSet();
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        var existing = await ReadCustomer(user, ct);
        if (existing != null) return existing.Value;

        var appUser = await _users.FindByNameAsync(user);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(422, "The account has no e-mail address, which billing requires.");
        try
        {
            var created = await _maxio.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = email.Split('@')[0], LastName = "Shopper", Email = email, Reference = user }
                }
            }, cancellationToken: ct);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
        {
            // A duplicate or an unknown outcome: the customer may exist already — re-read by reference.
            var again = await ReadCustomer(user, ct);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> ReadCustomer(string reference, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 3. page

    public Task<SubscriptionDto> GetSubscription(string? userName, int id, CancellationToken requestAborted) => RunAsync(async ct =>
        await ToDto(await Owned(id, userName, ct), ct), requestAborted);

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var (paid, truncated) = await IsPaid(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name, sub.Currency,
            sub.BalanceInCents, sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, paid, truncated);
    }

    /// <summary>paid is true only when nothing is owed: healthy state, no balance, and no open invoice with an amount due.</summary>
    private async Task<(bool Paid, bool Truncated)> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            return (false, false);
        if (sub.BalanceInCents is > 0) return (false, false);
        if (sub.Id is not int id) return (false, false);
        for (var page = 1; page <= 5; page++)
        {
            var res = await _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = 200
            }, cancellationToken: ct);
            var invoices = res.Invoices ?? [];
            foreach (var inv in invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, false);
            }
            if (invoices.Count < 200) return (true, false);
        }
        return (false, true); // cannot show nothing is owed
    }

    // ---------------------------------------------------------------- 4/5/6. state changes

    private async Task<SubscriptionDto> Transition(string? userName, int id, string action, Func<Subscription, string?> refuse,
        Func<Subscription, bool> reachedTarget, Func<Subscription, CancellationToken, Task> write, CancellationToken ct)
    {
        var key = $"act:{id}:{action}";
        var deadline = DateTime.UtcNow + Budget;
        var waited = false;
        while (true)
        {
            var sub = await Owned(id, userName, ct);
            if (await TryInsertClaim(key, null, ct))
            {
                try
                {
                    sub = await Owned(id, userName, ct);
                    if (waited && reachedTarget(sub)) return await ToDto(sub, ct); // the identical request just finished
                    var why = refuse(sub);
                    if (why != null) throw new BillingException(409, why);
                    try
                    {
                        await write(sub, ct);
                    }
                    catch (SdkConnectionException)
                    {
                        var after = await Owned(id, userName, ct); // unknown outcome: settle by re-reading
                        if (!reachedTarget(after)) throw new BillingException(503, "The billing system did not confirm the change; please check the subscription and retry.");
                    }
                    _log.LogInformation("Subscription {Id}: {Action} done", id, action);
                    return await ToDto(await Owned(id, userName, ct), ct);
                }
                finally
                {
                    await ReleaseClaim(key);
                }
            }
            waited = true;
            var claim = await ReadClaim(key, ct);
            if (claim != null && DateTime.UtcNow - claim.CreatedUtc > StaleClaim) await ReleaseClaim(key);
            if (DateTime.UtcNow > deadline) throw new BillingException(503, $"Another {action} on this subscription is still in progress.");
            await Task.Delay(250, ct);
        }
    }

    public Task<SubscriptionDto> Pause(string? userName, int id, CancellationToken requestAborted) => RunAsync(ct => Transition(userName, id, "pause",
        s => (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
            ? (s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt - DateTimeOffset.UtcNow < TimeSpan.FromHours(24)
                ? "A subscription cannot be paused within 24 hours of its renewal." : null)
            : $"A subscription in state '{s.State}' cannot be paused.",
        s => s.State == SubscriptionState.OnHold,
        async (s, c) => await _maxio.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        ct), requestAborted);

    public Task<SubscriptionDto> Resume(string? userName, int id, CancellationToken requestAborted) => RunAsync(ct => Transition(userName, id, "resume",
        s => s.State == SubscriptionState.OnHold ? null : $"A subscription in state '{s.State}' is not paused.",
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
        async (s, c) => await _maxio.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        ct), requestAborted);

    public Task<SubscriptionDto> Cancel(string? userName, int id, CancellationToken requestAborted) => RunAsync(ct => Transition(userName, id, "cancel",
        s => (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate)
            ? $"A subscription in state '{s.State}' cannot be cancelled." : null,
        s => s.State == SubscriptionState.Canceled,
        async (s, c) => await _maxio.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        ct), requestAborted);

    public Task<SubscriptionDto> Restart(string? userName, int id, CancellationToken requestAborted) => RunAsync(ct => Transition(userName, id, "restart",
        s => s.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted (state is '{s.State}').",
        s => s.State != SubscriptionState.Canceled,
        async (s, c) => await _maxio.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
        }, cancellationToken: c),
        ct), requestAborted);

    public Task<SubscriptionDto> Switch(string? userName, int id, SwitchRequest req, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        var plan = await OfferedPlan(req.PlanHandle, ct);
        return await Transition(userName, id, "switch:" + plan.Handle,
            s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) ? "The subscription is already on that plan." : null,
            s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal),
            async (s, c) =>
            {
                if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                {
                    await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
                    }, cancellationToken: c);
                    return;
                }
                // Cancelled / unpaid / trial ended / on hold / past due: change the product, then (for ended ones) reactivate on the new plan.
                await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: c);
                if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded)
                {
                    try
                    {
                        await _maxio.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new ReactivateSubscriptionRequest(),
                        }, cancellationToken: c);
                    }
                    catch (ApiException ex) when (ex is not ResponseDeserializationException)
                    {
                        throw new BillingException(409, "The subscription was moved to the new plan but could not be reactivated: " + (Describe(ex) ?? "refused by the billing system"), ex);
                    }
                }
            }, ct);
    }, requestAborted);

    // ---------------------------------------------------------------- 7. usage for a day

    public Task<UsageResponseDto> UsageForDay(string? userName, int id, string? date, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await Owned(id, userName, ct);

        var comps = await _maxio.SubscriptionComponents.ListSubscriptionComponents(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _maxio.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // Keep only usage whose own (site time zone) calendar date is the requested day.
                    if (u?.CreatedAt is not DateTimeOffset at || at.Date != day.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.Memo, at, QuantityOf(u.Quantity)));
                }
                if (batch.Count < 200) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries, truncated));
        }
        return new UsageResponseDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }, requestAborted);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- 8. new plan

    public Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is not decimal price || price <= 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice must be greater than 0 with at most two decimals.");
        if (string.IsNullOrWhiteSpace(req.Brand) && req.CatalogBrandId == null)
            throw new BillingException(400, "brand (name) or catalogBrandId is required.");

        // The plan's brand must be one of the shop's catalog brands.
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = req.CatalogBrandId != null
            ? brands.FirstOrDefault(b => b.Id == req.CatalogBrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingException(422, "The brand is not in the catalog.");

        var name = req.Name.Trim();
        var handle = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-');
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        // Claim the handle (primary key of the claim table), then create the Maxio product.
        var claimKey = "plan:" + handle;
        var deadline = DateTime.UtcNow + Budget;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var row = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == handle, ct);
            if (row?.MaxioProductId != null)
            {
                // Same request again: the same success. A different one for the same handle is a conflict.
                if (row.CatalogBrandId != brand.Id || row.Name != name)
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");
                return new PlanDto(row.Id, handle, row.Name, brand.Brand, brand.Id, price, null, "1 month");
            }
            if (await TryInsertClaim(claimKey, null, ct)) break;
            var existingClaim = await ReadClaim(claimKey, ct);
            if (existingClaim != null && DateTime.UtcNow - existingClaim.CreatedUtc > StaleClaim) await ReleaseClaim(claimKey);
            if (DateTime.UtcNow > deadline) throw new BillingException(503, "The plan is still being created.");
            await Task.Delay(250, ct);
        }

        BillingPlan? plan = null;
        try
        {
            plan = await _db.BillingPlans.FirstOrDefaultAsync(p => p.Handle == handle, ct);
            if (plan == null)
            {
                plan = new BillingPlan { Handle = handle, Name = name, CatalogBrandId = brand.Id };
                _db.BillingPlans.Add(plan);
                await _db.SaveChangesAsync(ct);
            }
            else if (plan.CatalogBrandId != brand.Id || plan.Name != name)
            {
                throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");
            }

            if (await ProductExists(handle, ct))
                throw new BillingException(409, $"A Maxio product with handle '{handle}' already exists and is not a plan of this shop.");
            var familyId = await FirstFamily(ct);
            int? productId;
            try
            {
                productId = await CreateProduct(familyId, name, handle, price, ct);
            }
            catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
            {
                // Refused or unknown: the product may exist already (slipped in / earlier attempt) — re-read by handle.
                productId = await ReadProductId(handle, ct);
                if (productId == null) throw;
            }
            plan.MaxioProductId = productId ?? throw new BillingException(502, "The billing system returned no product.");
            await _db.SaveChangesAsync(ct);
            return new PlanDto(plan.Id, handle, name, brand.Brand, brand.Id, price, null, "1 month");
        }
        catch
        {
            if (plan != null && plan.MaxioProductId == null)
            {
                _db.BillingPlans.Remove(plan); // nothing was created: free the handle
                try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
            }
            throw;
        }
        finally
        {
            await ReleaseClaim(claimKey);
        }
    }, requestAborted);

    private async Task<bool> ProductExists(string handle, CancellationToken ct) => await ReadProductId(handle, ct) != null;

    private async Task<int?> ReadProductId(string handle, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<string> FirstFamily(CancellationToken ct)
    {
        var fams = await _maxio.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var first = fams.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).OrderBy(f => f!.Id).FirstOrDefault();
        if (first?.Id == null) throw new BillingException(409, "No product family exists on the Maxio site to hold the plan.");
        return first.Id.Value.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<int?> CreateProduct(string familyId, string name, string handle, decimal price, CancellationToken ct)
    {
        var res = await _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
        {
            ProductFamilyId = familyId,
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Handle = handle,
                    Description = name,
                    PriceInCents = (long)(price * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                }
            }
        }, cancellationToken: ct);
        return res.Product?.Id;
    }

    // ---------------------------------------------------------------- 9. currency price

    private async Task<ProductPricePoint> ReadDefaultPricePoint(BillingPlan plan, CancellationToken ct)
    {
        var product = (await _maxio.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = plan.MaxioProductId!.Value }, cancellationToken: ct)).Product;
        var ppId = product?.DefaultProductPricePointId ?? throw new BillingException(409, "The plan's Maxio product has no default price point.");
        return (await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = plan.MaxioProductId!.Value,
            PricePointId = ppId,
            CurrencyPrices = true,
        }, cancellationToken: ct)).PricePoint ?? throw new BillingException(502, "The billing system returned no price point.");
    }

    public Task<CurrencyPricesResponseDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (currency is null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new BillingException(400, "currency must be a 3-letter code.");
        if (req.Price is not decimal price || price <= 0) throw new BillingException(400, "price must be greater than 0.");
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId && p.MaxioProductId != null, ct)
                   ?? throw new BillingException(404, "Plan not found.");

        var site = await ReadSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; the plan price already applies to it.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not enabled on the billing site.");

        var key = $"cur:{planId}:{currency}";
        var deadline = DateTime.UtcNow + Budget;
        while (!await TryInsertClaim(key, null, ct))
        {
            var claim = await ReadClaim(key, ct);
            if (claim != null && DateTime.UtcNow - claim.CreatedUtc > StaleClaim) await ReleaseClaim(key);
            if (DateTime.UtcNow > deadline) throw new BillingException(503, "Another price change for this currency is still in progress.");
            await Task.Delay(250, ct);
        }
        try
        {
            var pp = await ReadDefaultPricePoint(plan, ct);
            var ppId = pp.Id ?? throw new BillingException(502, "The price point has no id.");
            var existing = (pp.CurrencyPrices ?? []).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            var exact = (double)price;
            if (existing?.Id is int rowId)
            {
                if (existing.Price != exact) await UpdatePrice(plan.MaxioProductId!.Value, ppId, rowId, exact, ct);
            }
            else
            {
                // The create operation takes whole units; fractions are applied with the update that follows.
                var created = await SettledPriceWrite(plan.MaxioProductId!.Value, ppId, currency, async () =>
                    (await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct)).CurrencyPrices, ct);
                var row = created?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (row?.Id is int newId && row.Price != exact) await UpdatePrice(plan.MaxioProductId!.Value, ppId, newId, exact, ct);
            }
            var final = await ReadDefaultPricePoint(plan, ct);
            return new CurrencyPricesResponseDto(plan.Id, plan.Handle,
                (final.CurrencyPrices ?? []).Select(c => new CurrencyPriceDto(c.Currency, c.Price)).ToList());
        }
        finally
        {
            await ReleaseClaim(key);
        }
    }, requestAborted);

    private async Task UpdatePrice(int productId, int pricePointId, int rowId, double price, CancellationToken ct)
    {
        try
        {
            await _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = rowId, Price = price }] },
            }, cancellationToken: ct);
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: re-read the price point and accept it if the price landed.
            var pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct)).PricePoint;
            if (pp?.CurrencyPrices?.Any(c => c.Id == rowId && c.Price == price) != true)
                throw new BillingException(503, "The billing system did not confirm the price change; please retry.");
        }
    }

    private async Task<IReadOnlyList<CurrencyPrice>?> SettledPriceWrite(int productId, int pricePointId, string currency, Func<Task<IReadOnlyList<CurrencyPrice>>> write, CancellationToken ct)
    {
        try
        {
            return await write();
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: the row may have been created; look it up by currency on the price point.
            var pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct)).PricePoint;
            var found = pp?.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found is { Count: > 0 }) return found;
            throw new BillingException(503, "The billing system did not confirm the currency price; please retry.");
        }
    }

    // ---------------------------------------------------------------- 10. next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, NextBillingDateRequest req, CancellationToken requestAborted) => RunAsync(async ct =>
    {
        if (!DateTime.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        var sub = await ReadSub(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed on a schedule.");
        if (sub.CancelAtEndOfPeriod == true || sub.DelayedCancelAt != null)
            throw new BillingException(409, "The subscription is scheduled to cancel, so it will not be billed.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(422, "The next billing date must be in the future.");

        var key = $"nbd:{id}";
        var deadline = DateTime.UtcNow + Budget;
        while (!await TryInsertClaim(key, null, ct))
        {
            var claim = await ReadClaim(key, ct);
            if (claim != null && DateTime.UtcNow - claim.CreatedUtc > StaleClaim) await ReleaseClaim(key);
            if (DateTime.UtcNow > deadline) throw new BillingException(503, "Another date change on this subscription is still in progress.");
            await Task.Delay(250, ct);
        }
        try
        {
            try
            {
                await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: ct);
            }
            catch (SdkConnectionException) { /* unknown outcome: settled by the re-read below */ }

            var after = await ReadSub(id, ct);
            if (after.CurrentPeriodEndsAt?.Date != day.Date)
                throw new BillingException(502, "The billing system did not apply the requested billing date.");
            _log.LogInformation("Subscription {Id}: next billing date set", id);
            return await ToDto(after, ct);
        }
        finally
        {
            await ReleaseClaim(key);
        }
    }, requestAborted);
}
