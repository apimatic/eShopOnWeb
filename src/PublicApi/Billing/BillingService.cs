using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models.Enums;
using Sdk = MaxioAdvancedBilling.Models;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). The app keeps only ownership and claim rows
/// (shopper -> subscription, in-flight creations) in CatalogContext.
/// </summary>
public partial class BillingService
{
    private const string FamilyPrefix = "eshop-brand-";
    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _log = log;
    }

    // ------------------------------------------------------------------ error translation

    private static string Join(IEnumerable<string>? errs) => errs == null ? "" : string.Join("; ", errs);

    private static string? ListMessage(Sdk.ErrorListResponse1? b) => b == null ? null : Join(b.Errors);

    /// <summary>Runs one Maxio call and translates every SDK failure into a BillingException.</summary>
    private async Task<T> Run<T>(Func<Task<T>> call, Func<ApiException, string?>? describe = null)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio returned a response that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            string? reason = describe?.Invoke(ex) ?? RawReason(ex);
            throw Translate((int)ex.StatusCode, reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio call failed to connect");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private static string? RawReason(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            try { return Trim(raw.Error.ReadAsString()); } catch { return null; }
        }
        return null;
    }

    private static string? Json(object? body) => body == null ? null : Trim(System.Text.Json.JsonSerializer.Serialize(body));

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    private BillingException Translate(int status, string? reason, Exception inner)
    {
        _log.LogWarning("Maxio answered HTTP {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new BillingException(404, reason ?? "Not found in the billing system.", inner),
            401 or 403 => new BillingException(502, "The billing system is not available.", inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", inner),
            >= 500 => new BillingException(502, "The billing system failed to process the request.", inner),
            409 => new BillingException(409, reason ?? "The request conflicts with the current state.", inner),
            _ => new BillingException(422, reason ?? "The billing system refused the request.", inner),
        };
    }

    private static bool IsUnknownOutcome(BillingException ex) => ex.StatusCode is 502 or 504 or 503;

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryInsert<T>(T entity) where T : class
    {
        try
        {
            _db.Add(entity);
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release<T>(T entity) where T : class
    {
        try
        {
            if (_db.Entry(entity).State == EntityState.Detached) _db.Attach(entity);
            _db.Remove(entity);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not release a claim");
            _db.ChangeTracker.Clear();
        }
    }

    // ------------------------------------------------------------------ plans

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle != null && familyHandle.StartsWith(FamilyPrefix, StringComparison.Ordinal)
        && int.TryParse(familyHandle[FamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>Every non-archived product of the site: the set of plans this app offers.</summary>
    private async Task<List<Sdk.Product>> ListOfferedProducts(CancellationToken ct)
    {
        var all = new List<Sdk.Product>();
        const int perPage = 200;
        for (var page = 1; page <= 500; page++)
        {
            var batch = await Run(() => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = perPage }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < perPage) return all;
        }
        throw new BillingException(502, "The plan list is too long to be read completely.");
    }

    private static PlanDto ToDto(Sdk.Product p, Dictionary<int, string> brands)
    {
        var brandId = BrandIdOf(p.ProductFamily?.Handle);
        string? brand = null;
        if (brandId != null) brands.TryGetValue(brandId.Value, out brand);
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", cents, cents / 100m, p.Interval, p.IntervalUnit?.Value, brandId, brand);
    }

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct)
    {
        var products = await ListOfferedProducts(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);
        return products.Select(p => ToDto(p, brands)).ToList();
    }

    private async Task<Sdk.Product> ResolvePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var products = await ListOfferedProducts(ct);
        return products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------------ customers

    private static string CustomerReference(Shopper s) => "eshop:" + s.Key;

    private async Task<int> EnsureCustomer(Shopper shopper, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var claim = await _db.CustomerClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopper.Key, ct);
            if (claim?.MaxioCustomerId != null) return claim.MaxioCustomerId.Value;

            if (claim == null)
            {
                var mine = new CustomerClaim { ShopperKey = shopper.Key, CreatedAt = DateTimeOffset.UtcNow };
                if (!await TryInsert(mine)) continue; // somebody else claimed first: wait for their result
                return await CreateCustomer(shopper, mine, ct);
            }

            if (DateTimeOffset.UtcNow - claim.CreatedAt > TimeSpan.FromMinutes(2))
            {
                // The creator never finished: settle by reference, otherwise take the claim over.
                var found = await FindCustomer(shopper, ct);
                var tracked = await _db.CustomerClaims.FirstAsync(c => c.ShopperKey == shopper.Key, ct);
                if (found != null)
                {
                    tracked.MaxioCustomerId = found;
                    await _db.SaveChangesAsync(ct);
                    return found.Value;
                }
                await Release(tracked);
                continue;
            }
            await Task.Delay(400, ct);
        }
        throw new BillingException(409, "Your billing profile is being created, try again shortly.");
    }

    private async Task<int?> FindCustomer(Shopper shopper, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = CustomerReference(shopper) }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            // Everything else (including an unreadable body) is an unknown, never an absence.
            return await Run<int?>(() => throw ex);
        }
    }

    private async Task<int> CreateCustomer(Shopper shopper, CustomerClaim claim, CancellationToken ct)
    {
        try
        {
            var existing = await FindCustomer(shopper, ct);
            if (existing != null)
            {
                claim.MaxioCustomerId = existing;
                await _db.SaveChangesAsync(ct);
                return existing.Value;
            }
            if (string.IsNullOrWhiteSpace(shopper.Email))
                throw new BillingException(422, "No e-mail address is known for this shopper, so a billing profile cannot be created.");
            var local = shopper.Email.Split('@')[0];
            var created = await Run(() => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new Sdk.CreateCustomerRequest
                {
                    Customer = new Sdk.CreateCustomer { FirstName = local, LastName = "Shopper", Email = shopper.Email, Reference = CustomerReference(shopper) },
                },
            }, cancellationToken: ct), ex => ex is ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> e
                ? (e.Error.TryGetCustomerErrorResponse1(out var b) ? Json(b) ?? "The customer was refused." : null) : null);
            var id = created.Customer.Id ?? throw new BillingException(502, "The billing system did not return a customer id.");
            claim.MaxioCustomerId = id;
            await _db.SaveChangesAsync(ct);
            return id;
        }
        catch (BillingException ex) when (!IsUnknownOutcome(ex))
        {
            await Release(claim); // refused: nothing exists at Maxio
            throw;
        }
        // an unknown outcome leaves the claim in place; EnsureCustomer settles it by reference later
    }

    // ------------------------------------------------------------------ ownership

    private async Task<SubscriptionClaim> OwnedClaim(Shopper shopper, int subscriptionId, CancellationToken ct) =>
        await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopper.Key && c.MaxioSubscriptionId == subscriptionId, ct)
        ?? throw new BillingException(404, "Subscription not found.");

    private async Task<Sdk.Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Run(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    private async Task<Sdk.Subscription> ReadOwned(Shopper shopper, int id, CancellationToken ct)
    {
        await OwnedClaim(shopper, id, ct);
        var sub = await ReadSub(id, ct);
        if (sub.Customer?.Reference != null && sub.Customer.Reference != CustomerReference(shopper))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    // ------------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> Subscribe(Shopper shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await ResolvePlan(planHandle, ct);
        var handle = plan.Handle!;

        var existing = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopper.Key && c.PlanHandle == handle, ct);
        if (existing != null) throw await AlreadyHeld(existing, ct);

        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customerId = await EnsureCustomer(shopper, ct);

        var claim = new SubscriptionClaim { ShopperKey = shopper.Key, PlanHandle = handle, ClaimId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow };
        if (!await TryInsert(claim))
        {
            var other = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ShopperKey == shopper.Key && c.PlanHandle == handle, ct);
            throw other != null ? await AlreadyHeld(other, ct) : new BillingException(409, "A subscription to this plan is already being created.");
        }

        Sdk.Subscription sub;
        try
        {
            var created = await Run(() => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new Sdk.CreateSubscriptionRequest
                {
                    Subscription = new Sdk.CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = claim.ClaimId.ToString(),
                    },
                },
            }, cancellationToken: ct), ex => ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e
                ? (e.Error.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null) : null);
            sub = created.Subscription;
        }
        catch (BillingException ex) when (IsUnknownOutcome(ex))
        {
            // Outcome unknown: settle by the reference we sent.
            var found = await FindByReference(claim.ClaimId.ToString(), ct);
            if (found == null) throw new BillingException(ex.StatusCode, "The subscription may or may not have been created; check your subscriptions before trying again.", ex);
            sub = found;
        }
        catch (BillingException)
        {
            await Release(claim); // refused by Maxio: nothing was created
            throw;
        }

        var tracked = await _db.SubscriptionClaims.FirstAsync(c => c.ShopperKey == shopper.Key && c.PlanHandle == handle, ct);
        tracked.MaxioSubscriptionId = sub.Id;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Subscription {SubscriptionId} created for plan {Plan} (claim {Claim})", sub.Id, handle, claim.ClaimId);
        return await Describe(sub, ct);
    }

    private async Task<Sdk.Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (SdkException) { return null; }
    }

    private async Task<BillingException> AlreadyHeld(SubscriptionClaim claim, CancellationToken ct)
    {
        if (claim.MaxioSubscriptionId == null)
        {
            var found = await FindByReference(claim.ClaimId.ToString(), ct);
            if (found?.Id != null)
            {
                var tracked = await _db.SubscriptionClaims.FirstAsync(c => c.ShopperKey == claim.ShopperKey && c.PlanHandle == claim.PlanHandle, ct);
                tracked.MaxioSubscriptionId = found.Id;
                await _db.SaveChangesAsync(ct);
                claim = tracked;
            }
        }
        if (claim.MaxioSubscriptionId == null)
            return new BillingException(409, "A subscription to this plan is already being created.");
        return new BillingException(409, $"You already have subscription {claim.MaxioSubscriptionId} on this plan; restart it if it was cancelled.");
    }

    // ------------------------------------------------------------------ read

    private static readonly HashSet<string> OwingStates = new() { "past_due", "unpaid", "soft_failure", "suspended" };

    private static decimal? Money(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private async Task<bool> IsPaid(Sdk.Subscription sub, CancellationToken ct)
    {
        if (sub.State != null && OwingStates.Contains(sub.State.Value)) return false;
        if (sub.BalanceInCents > 0) return false;

        var invoicesKnown = false;
        const int perPage = 200;
        try
        {
            for (var page = 1; page <= 100; page++)
            {
                var r = await _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = perPage }, cancellationToken: ct);
                invoicesKnown = true;
                foreach (var inv in r.Invoices)
                {
                    var open = inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Pending || inv.Status == InvoiceStatus.Processing;
                    if (open && Money(inv.DueAmount) > 0) return false;
                }
                if (r.Invoices.Count < perPage) break;
            }
        }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (ApiException ex) when (sub.BalanceInCents != null)
        {
            _log.LogWarning("Invoices unavailable ({Status}); using the balance only", (int)ex.StatusCode);
            invoicesKnown = false;
        }
        catch (ApiException ex)
        {
            throw new BillingException(502, "The amount owed could not be determined.", ex);
        }
        if (sub.BalanceInCents == null && !invoicesKnown) throw new BillingException(502, "The amount owed could not be determined.");
        return true;
    }

    private async Task<SubscriptionDto> Describe(Sdk.Subscription sub, CancellationToken ct) =>
        new(sub.Id ?? 0, sub.State?.Value ?? "unknown", sub.Product?.Handle ?? "", sub.Product?.Name ?? "", sub.BalanceInCents ?? 0,
            await IsPaid(sub, ct), sub.CurrentPeriodEndsAt, sub.CancelAtEndOfPeriod ?? false);

    public async Task<SubscriptionDto> GetSubscription(Shopper shopper, int id, CancellationToken ct) =>
        await Describe(await ReadOwned(shopper, id, ct), ct);

    // ------------------------------------------------------------------ state changes

    private static string St(Sdk.Subscription s) => s.State?.Value ?? "unknown";

    private static Func<ApiException, string?> Typed422<TErr>(Func<TErr, string?> read) where TErr : ApiError =>
        ex => ex is ApiException<TErr> e ? read(e.Error) : null;

    /// <summary>A write whose connection failed (or a retried PUT/DELETE that met its own effect) is settled by re-reading.</summary>
    private async Task<Sdk.Subscription> Settle(Func<Task<Sdk.SubscriptionResponse>> call, int id, Func<Sdk.Subscription, bool> done, string failure, CancellationToken ct,
        Func<ApiException, string?>? describe = null)
    {
        try
        {
            return (await Run(call, describe)).Subscription ?? await ReadSub(id, ct);
        }
        catch (BillingException ex) when (IsUnknownOutcome(ex) || ex.StatusCode == 422)
        {
            try
            {
                var now = await ReadSub(id, ct);
                if (done(now)) return now;
            }
            catch (BillingException) { /* still unknown */ }
            if (IsUnknownOutcome(ex))
                throw new BillingException(ex.StatusCode, failure + " The outcome is unknown; check the subscription before retrying.", ex);
            throw new BillingException(409, ex.Message, ex);
        }
    }

    public async Task<SubscriptionDto> Pause(Shopper shopper, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(shopper, id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription that is {St(sub)} cannot be paused.");
        var after = await Settle(() => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            id, s => s.State == SubscriptionState.OnHold, "The subscription could not be paused.", ct,
            Typed422<MaxioAdvancedBilling.Errors.PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
        return await Describe(after, ct);
    }

    public async Task<SubscriptionDto> Resume(Shopper shopper, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(shopper, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"A subscription that is {St(sub)} is not paused.");
        var after = await Settle(() => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            id, s => s.State != SubscriptionState.OnHold, "The subscription could not be resumed.", ct,
            Typed422<MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
        return await Describe(after, ct);
    }

    public async Task<SubscriptionDto> Cancel(Shopper shopper, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(shopper, id, ct);
        if (sub.State == SubscriptionState.Canceled) throw new BillingException(409, "The subscription is already cancelled.");
        var after = await Settle(() => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            id, s => s.State == SubscriptionState.Canceled, "The subscription could not be cancelled.", ct,
            Typed422<MaxioAdvancedBilling.Errors.CancelSubscriptionError>(e =>
                e.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : null));
        return await Describe(after, ct);
    }

    public async Task<SubscriptionDto> Restart(Shopper shopper, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(shopper, id, ct);
        if (sub.State != SubscriptionState.Canceled) throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {St(sub)}.");
        var after = await Reactivate(id, ct);
        return await Describe(after, ct);
    }

    private Task<Sdk.Subscription> Reactivate(int id, CancellationToken ct) =>
        Settle(() => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new Sdk.ReactivateSubscriptionRequest { PreserveBalance = true },
        }, cancellationToken: ct),
            id, s => s.State != SubscriptionState.Canceled, "The subscription could not be restarted.", ct,
            Typed422<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));

    // ------------------------------------------------------------------ switch

    public async Task<SubscriptionDto> Switch(Shopper shopper, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await ReadOwned(shopper, id, ct);
        var plan = await ResolvePlan(planHandle, ct);
        var target = plan.Handle!;
        if (sub.Product?.Handle == target) throw new BillingException(409, "The subscription is already on this plan.");

        var old = await _db.SubscriptionClaims.AsNoTracking().FirstAsync(c => c.ShopperKey == shopper.Key && c.MaxioSubscriptionId == id, ct);
        var claim = new SubscriptionClaim { ShopperKey = shopper.Key, PlanHandle = target, ClaimId = Guid.NewGuid(), MaxioSubscriptionId = id, CreatedAt = DateTimeOffset.UtcNow };
        if (!await TryInsert(claim)) throw new BillingException(409, "You already hold a subscription on that plan.");

        var moved = false; // set once the product really changed: from then on the new claim must stay
        try
        {
            Sdk.Subscription after;
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                after = await Settle(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new Sdk.SubscriptionProductMigrationRequest { Migration = new Sdk.SubscriptionProductMigration { ProductHandle = target } },
                }, cancellationToken: ct),
                    id, s => s.Product?.Handle == target, "The plan could not be switched.", ct,
                    Typed422<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
            }
            else
            {
                after = await Settle(() => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new Sdk.UpdateSubscriptionRequest { Subscription = new Sdk.UpdateSubscription { ProductHandle = target } },
                }, cancellationToken: ct),
                    id, s => s.Product?.Handle == target, "The plan could not be switched.", ct,
                    Typed422<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? ListMessage(b) : null));
            }
            if (after.Product?.Handle != target) after = await ReadSub(id, ct);
            if (after.Product?.Handle != target) throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
            moved = true;
            await Release(old);
            if (sub.State == SubscriptionState.Canceled)
            {
                // Switching puts the shopper on the new plan: a cancelled subscription is brought back on it.
                try { after = await Reactivate(id, ct); }
                catch (BillingException ex)
                {
                    throw new BillingException(ex.StatusCode, "The subscription is now on the new plan but could not be reactivated: " + ex.Message, ex);
                }
            }
            return await Describe(after, ct);
        }
        catch (BillingException ex) when (!IsUnknownOutcome(ex) && !moved)
        {
            await Release(claim);
            throw;
        }
    }
}
