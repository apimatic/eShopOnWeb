using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio-backed billing. One catch ladder (<see cref="Translate"/>) converts every SDK failure
/// into a <see cref="BillingException"/> with a caller-safe reason.
/// </summary>
public class MaxioBilling : IMaxioBilling, IDisposable
{
    private const int MaxPages = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBilling> _logger;
    private readonly CancellationTokenSource _budget;

    public MaxioBilling(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        CatalogContext db, IHttpContextAccessor accessor, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _logger = logger;
        // One 30 s budget for the whole request, linked to the caller going away.
        _budget = CancellationTokenSource.CreateLinkedTokenSource(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        _budget.CancelAfter(TimeSpan.FromSeconds(30));
    }

    private CancellationToken Ct => _budget.Token;

    public void Dispose() => _budget.Dispose();

    // ------------------------------------------------------------------ errors

    private static string? JoinErrors(ErrorListResponse1? l) =>
        l is null ? null : string.Join("; ", l.Errors);

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null,
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) && c.Errors is not null
            ? JsonSerializer.Serialize(c.Errors) : null,
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors is not null
            ? JsonSerializer.Serialize(m.Errors) : null,
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors is not null
            ? JsonSerializer.Serialize(m.Errors) : null,
        _ => null
    };

    /// <summary>The single mapping from SDK failure to HTTP outcome.</summary>
    private BillingException Translate(Exception ex, int refusalStatus = 422)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case ResponseDeserializationException d when (int)d.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio returned an unreadable success body");
                return new BillingException(502, "The billing system's answer could not be read; the outcome is unknown.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var detail = Detail(api);
                _logger.LogWarning("Maxio refused a call with HTTP {Status}: {Detail}", status, detail);
                if (status is 401 or 403)
                    return new BillingException(502, "The billing system is not available.", ex);
                if (status == 429)
                    return new BillingException(503, "The billing system is busy; try again shortly.", ex);
                if (status == 404)
                    return new BillingException(404, "Not found in the billing system.", ex);
                if (status is >= 400 and < 500)
                {
                    return new BillingException(refusalStatus,
                        string.IsNullOrWhiteSpace(detail) ? "The billing system refused the request." : detail, ex);
                }
                return new BillingException(502, "The billing system failed to process the request.", ex);
            }
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are not usable");
                return new BillingException(502, "The billing system is not available.", ex);
            case OperationCanceledException when _budget.IsCancellationRequested:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            default:
                return new BillingException(500, "Unexpected billing failure.", ex);
        }
    }

    private bool Translatable(Exception ex) => ex is not OperationCanceledException || _budget.IsCancellationRequested;

    private async Task<T> Call<T>(Func<Task<T>> call, int refusalStatus = 422)
    {
        try { return await call(); }
        catch (Exception ex) when (Translatable(ex))
        {
            throw Translate(ex, refusalStatus);
        }
    }

    private static bool IsNotFound(Exception ex) => ex is ApiException { StatusCode: HttpStatusCode.NotFound };

    /// <summary>
    /// A write: when the connection fails (or a 2xx body cannot be read) the provider may have acted, so the
    /// outcome is settled by re-reading with <paramref name="settle"/> before answering.
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> call, Func<Task<T?>> settle, int refusalStatus = 422) where T : class
    {
        try { return await call(); }
        catch (BillingException) { throw; }
        catch (Exception ex) when (ex is SdkConnectionException
                                   || (ex is ResponseDeserializationException d && (int)d.StatusCode is >= 200 and < 300))
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown; re-reading to settle it");
            T? settled;
            try { settled = await settle(); }
            catch (Exception inner) when (Translatable(inner))
            {
                throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", inner);
            }
            if (settled is not null) return settled;
            throw new BillingException(502, "The billing system did not apply the request.", ex);
        }
        catch (Exception ex) when (Translatable(ex))
        {
            throw Translate(ex, refusalStatus);
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaimAsync(string key)
    {
        var claim = new MaxioClaim { Key = key, State = "Pending", CreatedAtUtc = DateTime.UtcNow };
        _db.MaxioClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(Ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task<MaxioClaim?> FindClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        return await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, Ct);
    }

    private async Task SetClaimAsync(string key, string state, int? maxioId)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
        if (c is null) return;
        c.State = state;
        c.MaxioId = maxioId ?? c.MaxioId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key, CancellationToken.None);
        if (c is null) return;
        _db.MaxioClaims.Remove(c);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ identity & ownership

    private static string ReferenceFor(string username) => "eshop:" + username.Trim().ToLowerInvariant();

    private async Task<Customer?> FindCustomerAsync(string username)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = ReferenceFor(username) }, cancellationToken: Ct);
            return r.Customer;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null; // only a genuine 404 means "no customer yet"
        }
        catch (Exception ex) when (Translatable(ex))
        {
            throw Translate(ex);
        }
    }

    private async Task<Subscription> RequireOwnedAsync(string username, int subscriptionId)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var customer = await FindCustomerAsync(username);
        if (customer?.Id is not int customerId) throw notFound;

        var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: Ct));
        if (!subs.Any(s => s.Subscription?.Id == subscriptionId)) throw notFound;

        // Re-read for the full, current record.
        var sub = await ReadAsync(subscriptionId);
        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    private async Task<Subscription> ReadAsync(int subscriptionId)
    {
        var r = await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && !(s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    // ------------------------------------------------------------------ plans

    private async Task<List<Product>> LoadPlansAsync()
    {
        var brandNames = (await _brands.ListAsync(Ct)).Select(b => b.Brand.Trim().ToLowerInvariant()).ToHashSet();
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: Ct));
            foreach (var pr in batch)
            {
                var prod = pr.Product;
                if (prod is null || prod.ArchivedAt is not null || string.IsNullOrWhiteSpace(prod.Handle)) continue;
                var family = prod.ProductFamily?.Name?.Trim().ToLowerInvariant();
                if (family is not null && brandNames.Contains(family)) plans.Add(prod);
            }
            if (batch.Count < 200) return plans;
        }
        throw new BillingException(502, "The plan catalogue could not be read completely.");
    }

    private async Task<Product> ResolvePlanAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(422, "A plan handle is required.");
        var plan = (await LoadPlansAsync()).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(422, $"Unknown plan '{handle}'.");
    }

    private static PlanDto ToPlanDto(Product p, bool subscribed) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.ProductFamily?.Name ?? "", (p.PriceInCents ?? 0) / 100m, subscribed);

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(string username)
    {
        var plans = await LoadPlansAsync();
        var heldHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var customer = await FindCustomerAsync(username);
        if (customer?.Id is int cid)
        {
            var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = cid }, cancellationToken: Ct));
            foreach (var s in subs)
                if (s.Subscription is { } sub && IsLive(sub.State) && sub.Product?.Handle is { } h) heldHandles.Add(h);
        }
        return plans.Select(p => ToPlanDto(p, p.Handle is not null && heldHandles.Contains(p.Handle))).ToList();
    }

    // ------------------------------------------------------------------ subscribe

    private async Task<int> EnsureCustomerAsync(string username)
    {
        var existing = await FindCustomerAsync(username);
        if (existing?.Id is int id) return id;

        var reference = ReferenceFor(username);
        var email = username.Trim();
        var at = email.IndexOf('@');
        if (at <= 0) throw new BillingException(422, "Your account has no e-mail address, so it cannot be billed.");

        var key = "cust:" + reference;
        if (!await TryClaimAsync(key))
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(1000, Ct);
                if ((await FindCustomerAsync(username))?.Id is int other) return other;
            }
            throw new BillingException(409, "Your billing profile is being created; retry shortly.");
        }

        try
        {
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = email[..at],
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference
                        }
                    }
                }, requestOptions: NoRetry, cancellationToken: Ct),
                async () =>
                {
                    var c = await FindCustomerRawAsync(username);
                    return c is null ? null : new CustomerResponse { Customer = c };
                });
            var newId = created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
            await SetClaimAsync(key, "Active", newId);
            return newId;
        }
        catch (BillingException ex) when (ex.Status != 504)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    // read without translating errors (used while settling)
    private async Task<Customer?> FindCustomerRawAsync(string username)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = ReferenceFor(username) }, cancellationToken: Ct)).Customer;
        }
        catch (Exception ex) when (IsNotFound(ex)) { return null; }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string username, string planHandle)
    {
        var plan = await ResolvePlanAsync(planHandle);
        var handle = plan.Handle!;
        var reference = ReferenceFor(username);
        var key = $"sub:{reference}:{handle.ToLowerInvariant()}";

        if (!await TryClaimAsync(key))
        {
            var existing = await FindClaimAsync(key);
            var stale = false;
            if (existing?.MaxioId is int existingId)
            {
                var s = await ReadAsync(existingId);
                if (IsLive(s.State))
                    throw new BillingException(409, $"You are already subscribed to this plan (subscription {existingId}).");
                stale = true;
            }
            else if (existing is not null)
            {
                // Pending/Unknown without an id: settle by looking at what Maxio holds for this customer.
                var customer = await FindCustomerAsync(username);
                if (customer?.Id is int cid)
                {
                    var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = cid }, cancellationToken: Ct));
                    var held = subs.Select(x => x.Subscription).FirstOrDefault(x =>
                        x is not null && IsLive(x.State) && string.Equals(x.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase));
                    if (held is not null)
                        throw new BillingException(409, $"You are already subscribed to this plan (subscription {held.Id}).");
                }
                if (existing.State == "Pending" && DateTime.UtcNow - existing.CreatedAtUtc < TimeSpan.FromMinutes(2))
                    throw new BillingException(409, "A subscription to this plan is already being created.");
                stale = true;
            }
            if (!stale) throw new BillingException(409, "A subscription to this plan is already being created.");
            await ReleaseClaimAsync(key);
            if (!await TryClaimAsync(key))
                throw new BillingException(409, "A subscription to this plan is already being created.");
        }

        try
        {
            var customerId = await EnsureCustomerAsync(username);
            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: Ct));
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var started = DateTimeOffset.UtcNow.AddMinutes(-1);

            var created = await Write(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method
                        }
                    }
                }, requestOptions: NoRetry, cancellationToken: Ct),
                async () =>
                {
                    var subs = await _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: Ct);
                    var match = subs.Select(x => x.Subscription).FirstOrDefault(x => x is not null
                        && string.Equals(x.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
                        && x.CreatedAt >= started && IsLive(x.State));
                    return match is null ? null : new SubscriptionResponse { Subscription = match };
                });

            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            await SetClaimAsync(key, "Active", sub.Id);
            return await ToDtoAsync(sub);
        }
        catch (BillingException ex) when (ex.Status != 504)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
        catch (BillingException)
        {
            await SetClaimAsync(key, "Unknown", null); // outcome unknown: settled by the next subscribe
            throw;
        }
    }

    // ------------------------------------------------------------------ subscription page

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, string? warning = null)
    {
        var balanceCents = sub.BalanceInCents ?? 0;
        var due = balanceCents > 0 ? balanceCents / 100m : 0m;
        var owes = balanceCents > 0;

        // Open invoices on this subscription also count as money owed.
        for (var page = 1; page <= 10 && !owes; page++)
        {
            var p = page;
            var inv = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = 200
            }, cancellationToken: Ct));
            var list = inv.Invoices ?? [];
            foreach (var i in list)
            {
                if (i.DueAmount is null || !decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
                    throw new BillingException(502, "An invoice amount could not be read.");
                if (amount > 0) { owes = true; due += amount; }
            }
            if (list.Count < 200) break;
            if (page == 10 && !owes) throw new BillingException(502, "The invoices could not be read completely.");
        }

        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(), sub.Product?.Handle, sub.Product?.Name,
            !owes, due, sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, warning);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string username, int subscriptionId)
    {
        var sub = await RequireOwnedAsync(username, subscriptionId);
        return await ToDtoAsync(sub);
    }

    // ------------------------------------------------------------------ state changes

    private async Task<SubscriptionDto> StateChangeAsync(string username, int id,
        Func<SubscriptionState?, string?> refuse, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> reached)
    {
        var sub = await RequireOwnedAsync(username, id);
        if (refuse(sub.State) is { } reason) throw new BillingException(409, reason);

        var response = await Write(write, async () =>
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct);
            return r.Subscription is { } s && reached(s) ? new SubscriptionResponse { Subscription = s } : null;
        }, refusalStatus: 409);

        var result = response.Subscription ?? await ReadAsync(id);
        return await ToDtoAsync(result);
    }

    public Task<SubscriptionDto> PauseAsync(string username, int id) => StateChangeAsync(username, id,
        s => s == SubscriptionState.Active || s == SubscriptionState.Trialing ? null : $"A subscription in state '{s}' cannot be paused.",
        () => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, requestOptions: NoRetry, cancellationToken: Ct),
        s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string username, int id) => StateChangeAsync(username, id,
        s => s == SubscriptionState.OnHold ? null : $"A subscription in state '{s}' is not paused.",
        () => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, requestOptions: NoRetry, cancellationToken: Ct),
        s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string username, int id) => StateChangeAsync(username, id,
        s => s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate
            ? $"A subscription in state '{s}' cannot be cancelled." : null,
        () => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, requestOptions: NoRetry, cancellationToken: Ct),
        s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string username, int id) => StateChangeAsync(username, id,
        s => s == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted (state is '{s}').",
        () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true }
        }, requestOptions: NoRetry, cancellationToken: Ct),
        s => s.State != SubscriptionState.Canceled);

    public async Task<SubscriptionDto> SwitchAsync(string username, int id, string planHandle)
    {
        var sub = await RequireOwnedAsync(username, id);
        var plan = await ResolvePlanAsync(planHandle);
        var handle = plan.Handle!;
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        var live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        var blocked = sub.State == SubscriptionState.Pending || sub.State == SubscriptionState.AwaitingSignup
            || sub.State == SubscriptionState.Assessing || sub.State == SubscriptionState.Paused
            || sub.State == SubscriptionState.Suspended || sub.State == SubscriptionState.Expired
            || sub.State == SubscriptionState.FailedToCreate;
        if (blocked) throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be switched.");

        Task<SubscriptionResponse> Migrate(bool preservePeriod) => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod }
                }
            }, requestOptions: NoRetry, cancellationToken: Ct);

        Task<SubscriptionResponse> Update() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription { ProductHandle = handle, ProductChangeDelayed = false }
            }
        }, requestOptions: NoRetry, cancellationToken: Ct);

        async Task<SubscriptionResponse> MigrateWithFallback()
        {
            try { return await Migrate(true); }
            catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422
                && (JoinForRetry(ex)?.Contains("prorated", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return await Migrate(false);
            }
        }

        await Write(() => live ? MigrateWithFallback() : Update(), async () =>
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct);
            return string.Equals(r.Subscription?.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
                ? new SubscriptionResponse { Subscription = r.Subscription } : null;
        }, refusalStatus: 409);

        var after = await ReadAsync(id);
        if (!string.Equals(after.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
        return await ToDtoAsync(after);
    }

    private static string? JoinForRetry(ApiException<MigrateSubscriptionProductError> ex) =>
        ex.Error.TryGetErrorListResponse1(out var l) ? JoinErrors(l) : null;

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayDto> GetUsageAsync(string username, int subscriptionId, DateOnly date)
    {
        await RequireOwnedAsync(username, subscriptionId);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct));
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        var result = new List<UsageComponentDto>();
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.Kind == ComponentKind.MeteredComponent))
        {
            if (c?.ComponentId is not int componentId) continue;
            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= 25; page++)
            {
                var p = page;
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since, UntilDate = until, Page = p, PerPage = 200
                }, cancellationToken: Ct));
                foreach (var u in batch.Select(x => x.Usage))
                {
                    if (u?.CreatedAt is not { } created || DateOnly.FromDateTime(created.DateTime) != date) continue;
                    entries.Add(new UsageEntryDto(u.Id, created, ReadQuantity(u), u.Memo));
                }
                if (batch.Count < 200) { complete = true; break; }
            }
            if (!complete) throw new BillingException(502, "The usage could not be read completely.");
            if (entries.Count > 0)
                result.Add(new UsageComponentDto(componentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDayDto(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal ReadQuantity(Usage u)
    {
        if (u.Quantity is { } q)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "A usage quantity could not be read.");
    }

    // ------------------------------------------------------------------ staff: plans

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(422, "A plan name is required.");
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(422, "The monthly price must be zero or more, with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(422, "A brand is required.");

        var brands = await _brands.ListAsync(Ct);
        var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(brand, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (match is null)
            throw new BillingException(422, $"Unknown brand '{brand}'. Valid brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var familyId = await EnsureFamilyAsync(match);
        var trimmed = name.Trim();

        var existing = await Call(() => ListProductsInFamilyAsync(familyId));
        if (existing.Any(p => string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(409, "A plan with this name already exists for the brand.");

        var key = $"plan:{match.Id}:{trimmed.ToLowerInvariant()}";
        if (!await TryClaimAsync(key))
            throw new BillingException(409, "A plan with this name already exists for the brand.");
        try
        {
            var created = await Write(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = trimmed,
                            Handle = MakeHandle(trimmed),
                            Description = $"{trimmed} ({match.Brand}) monthly plan",
                            PriceInCents = (long)Math.Round(monthlyPrice * 100, MidpointRounding.AwayFromZero),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, requestOptions: NoRetry, cancellationToken: Ct),
                async () =>
                {
                    var p = (await ListProductsInFamilyAsync(familyId))
                        .FirstOrDefault(x => string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase));
                    return p is null ? null : new ProductResponse { Product = p };
                });
            var product = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            await SetClaimAsync(key, "Active", product.Id);
            return ToPlanDto(product, false);
        }
        catch (BillingException ex) when (ex.Status != 504)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    /// <summary>Products created on a Maxio site without an explicit handle have none, so a plan always gets one.</summary>
    private static string MakeHandle(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        if (slug.Length == 0) slug = "plan";
        return slug + "-" + Guid.NewGuid().ToString("N")[..6];
    }

    private async Task<List<Product>> ListProductsInFamilyAsync(int familyId)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: Ct);
            foreach (var b in batch)
                if (b.Product is { } prod && prod.ProductFamily?.Id == familyId && prod.ArchivedAt is null) all.Add(prod);
            if (batch.Count < 200) return all;
        }
        throw new BillingException(502, "The plan catalogue could not be read completely.");
    }

    private async Task<int?> FindFamilyAsync(string brand)
    {
        var fams = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct);
        return fams.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand)
    {
        var found = await Call(() => FindFamilyAsync(brand.Brand));
        if (found is int id) return id;

        var key = $"fam:{brand.Id}";
        if (!await TryClaimAsync(key))
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(1000, Ct);
                if (await Call(() => FindFamilyAsync(brand.Brand)) is int other) return other;
            }
            throw new BillingException(409, "The brand's plan family is being created; retry shortly.");
        }
        try
        {
            var created = await Write(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                }, requestOptions: NoRetry, cancellationToken: Ct),
                async () =>
                {
                    var fid = await FindFamilyAsync(brand.Brand);
                    return fid is null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = fid, Name = brand.Brand } };
                });
            var newId = created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no plan family.");
            await SetClaimAsync(key, "Active", newId);
            return newId;
        }
        catch (BillingException ex) when (ex.Status != 504)
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(422, "A currency is required.");
        if (price < 0) throw new BillingException(422, "The price must be zero or more.");
        var code = currency.Trim().ToUpperInvariant();

        var plan = (await LoadPlansAsync()).FirstOrDefault(p => p.Id == planId)
                   ?? throw new BillingException(404, "Plan not found.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: Ct))).Site;
        var allowed = (site?.NonPrimaryCurrencies ?? []).Select(c => c.ToUpperInvariant()).ToList();
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the plan's primary currency; set the monthly price instead.");
        if (!allowed.Contains(code))
            throw new BillingException(422, $"Currency {code} is not enabled on the billing site. Enabled: {string.Join(", ", allowed)}.");

        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no price point.");
        var point = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
        }, cancellationToken: Ct))).PricePoint ?? throw new BillingException(502, "The plan's price point could not be read.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(422, "The plan has trial or setup pricing, which is not supported for currency prices.");

        var existingPrice = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        var key = $"cur:{pricePointId}:{code}";
        if (!await TryClaimAsync(key))
            throw new BillingException(409, "A currency price for this plan is being set.");
        try
        {
            CurrencyPrice? result;
            if (existingPrice?.Id is int existingId)
            {
                result = await UpdateCurrencyAsync(pricePointId, existingId, price);
            }
            else
            {
                var created = await Write(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = (int)Math.Round(price, MidpointRounding.AwayFromZero),
                                    Role = CurrencyPriceRole.Baseline
                                }
                            ]
                        }
                    }, requestOptions: NoRetry, cancellationToken: Ct),
                    async () =>
                    {
                        var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                        {
                            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
                        }, cancellationToken: Ct)).PricePoint;
                        var m = pp?.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
                        return m is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = m } : null;
                    });
                result = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (result?.Id is int newId && (decimal)(result.Price ?? 0) != price)
                    result = await UpdateCurrencyAsync(pricePointId, newId, price);
            }
            if (result is null || (decimal)(result.Price ?? double.NaN) != price)
                throw new BillingException(502, "The billing system did not record the requested price.");
            return new CurrencyPriceDto(planId, code, (decimal)result.Price!.Value, result.FormattedPrice);
        }
        finally
        {
            await ReleaseClaimAsync(key);
        }
    }

    private async Task<CurrencyPrice?> UpdateCurrencyAsync(int pricePointId, int currencyPriceId, decimal price)
    {
        var updated = await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest
            {
                CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }]
            }
        }, requestOptions: NoRetry, cancellationToken: Ct));
        return updated.CurrencyPrices?.FirstOrDefault(c => c.Id == currencyPriceId);
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date)
    {
        var sub = await ReadAsync(subscriptionId);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription in state '{sub.State}' has no next billing date to change.");
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        await Write(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: Ct),
            async () =>
            {
                var r = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct)).Subscription;
                return Matches(r, date) ? new SubscriptionResponse { Subscription = r } : null;
            });

        var after = await ReadAsync(subscriptionId);
        if (!Matches(after, date))
            throw new BillingException(502, "The billing system did not move the next billing date.");
        return await ToDtoAsync(after);
    }

    private static bool Matches(Subscription? s, DateOnly date) =>
        s is not null && (
            (s.CurrentPeriodEndsAt is { } a && DateOnly.FromDateTime(a.DateTime) == date) ||
            (s.NextAssessmentAt is { } b && DateOnly.FromDateTime(b.DateTime) == date));
}
