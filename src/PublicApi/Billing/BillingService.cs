using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Enum;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every public method runs inside one
/// total budget; every SDK call goes through <see cref="MaxioGateway"/>.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private const string ReferencePrefix = "eshop:";
    private const string BrandHandlePrefix = "brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _log = log;
    }

    private static CancellationTokenSource Bound(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---------------------------------------------------------------- plans

    private record Listed(IReadOnlyList<Product> Products, bool Truncated);

    /// <summary>The one set of plans a shopper may subscribe to: every non-archived Maxio product.</summary>
    private async Task<Listed> ListPlansAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await MaxioGateway.Run(() => _client.Products.ListProducts(
                new R.Products.ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            if (batch.Count == 0) return new Listed(all, false);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (batch.Count < PerPage) return new Listed(all, false);
        }
        return new Listed(all, true);
    }

    private async Task<Product> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw BillingException.BadRequest("planHandle is required.");
        var listed = await ListPlansAsync(ct);
        var plan = listed.Products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (listed.Truncated) throw new BillingException(503, "The plan list is incomplete; cannot confirm the plan. Try again later.");
        throw BillingException.BadRequest($"Unknown or unavailable plan '{handle}'.");
    }

    private async Task<Dictionary<int, string>> BrandNamesAsync()
    {
        var brands = await _brands.ListAsync();
        return brands.ToDictionary(b => b.Id, b => b.Brand);
    }

    private static PlanDto ToDto(Product p, IReadOnlyDictionary<int, string> brands)
    {
        int? brandId = null;
        string? brandName;
        var fh = p.ProductFamily?.Handle;
        if (fh is not null && fh.StartsWith(BrandHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandHandlePrefix.Length..], out var id))
        {
            brandId = id;
            brandName = brands.TryGetValue(id, out var n) ? n : p.ProductFamily?.Name;
        }
        else brandName = p.ProductFamily?.Name;
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, cents / 100m, cents, brandId, brandName);
    }

    public async Task<ListPlansResponse> ListPlans(CancellationToken requestCt)
    {
        using var cts = Bound(requestCt);
        var listed = await ListPlansAsync(cts.Token);
        var brands = await BrandNamesAsync();
        var response = new ListPlansResponse { Truncated = listed.Truncated };
        response.Plans.AddRange(listed.Products.Select(p => ToDto(p, brands)));
        return response;
    }

    // ------------------------------------------------------------- customers

    private static string ReferenceFor(string userName) => ReferencePrefix + userName.Trim().ToLowerInvariant();

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await MaxioGateway.Run(() => _client.Customers.ReadCustomerByReference(
                new R.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return r.Customer;
        }
        catch (MaxioRefusal e) when (e.Status == 404) { return null; }
    }

    /// <summary>Find the caller's customer, or create it. Remedy: a create refused because the customer now exists re-reads it.</summary>
    private async Task<Customer> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null) return existing;

        var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
        var email = userName.Contains('@') ? userName.Trim() : $"{local}@eshop.example.com";
        try
        {
            var created = await MaxioGateway.Run(() => _client.Customers.CreateCustomer(
                new R.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference }
                    }
                }, cancellationToken: ct));
            return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        catch (MaxioRefusal e) when (e.Status == 422)
        {
            // Remedy: the reference is taken (another request just made it): re-read, use that customer.
            _log.LogWarning("Customer create refused ({Status}); re-reading {Reference}", e.Status, reference);
            return await FindCustomerAsync(reference, ct) ?? throw e;
        }
        catch (MaxioUnknownOutcome)
        {
            // Settle: the create may have landed. Re-read by the reference we sent.
            return await FindCustomerAsync(reference, ct)
                ?? throw new BillingException(502, "The billing system did not confirm the customer; nothing was created. Try again.");
        }
    }

    // ----------------------------------------------------------- subscriptions

    private static string SafeUser(string? userName) =>
        string.IsNullOrWhiteSpace(userName) ? throw new BillingException(401, "Sign in to continue.") : userName;

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await MaxioGateway.Run(() => _client.Subscriptions.ReadSubscription(
            new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Read a subscription and require it belongs to the caller (404 otherwise: existence stays hidden).</summary>
    private async Task<Subscription> ReadOwnedAsync(string userName, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (MaxioRefusal e) when (e.Status is 404 or 422) { throw BillingException.NotFound("Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, ReferenceFor(userName), StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    private static bool Is(Subscription s, params OpenStringEnum<SubscriptionState>[] states) =>
        s.State is { } st && states.Any(x => st == x);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var owes = await OwesAsync(s, ct);
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents ?? 0,
            Paid = !owes,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextBillingAt = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt
        };
    }

    /// <summary>
    /// "Owes money": balance above zero, an open invoice with an amount due, or a state that means payment failed.
    /// </summary>
    private async Task<bool> OwesAsync(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return true;
        if (Is(s, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure)) return true;
        if (s.Id is not { } id) return false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var r = await MaxioGateway.Run(() => _client.Invoices.ListInvoices(
                new R.Invoices.ListInvoicesRequest { SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage }, cancellationToken: ct));
            var invoices = r.Invoices ?? new List<Invoice>();
            if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                return true;
            if (invoices.Count < PerPage) return false;
        }
        // Could not see every invoice: refuse to guess.
        throw new BillingException(503, "Could not confirm what is owed; try again later.");
    }

    public async Task<SubscriptionDto> Subscribe(string? userName, string? planHandle, CancellationToken requestCt)
    {
        userName = SafeUser(userName);
        using var cts = Bound(requestCt);
        var ct = cts.Token;

        // The handle must be one the plan listing offers.
        var plan = await RequirePlanAsync(planHandle, ct);
        var customer = await EnsureCustomerAsync(userName, ct);
        var reference = ReferenceFor(userName);

        // Friendly refusal for a sequential repeat (the claim below is the concurrency refusal).
        var mine = await SubscriptionsOfAsync(customer, ct);
        if (mine.Any(s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal) && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)))
            throw BillingException.Conflict($"You already have a subscription to '{plan.Handle}'.");

        var method = await CollectionMethodAsync(ct);

        // claim -> SDK call -> release
        var claim = new SubscriptionClaim { CustomerReference = reference, PlanHandle = plan.Handle! };
        _db.SubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception e) when (e is DbUpdateException or ArgumentException) // the store refused the second claim (the in-memory store raises ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw BillingException.Conflict("A subscription request for this plan is already in progress.");
        }

        try
        {
            var subRef = Guid.NewGuid().ToString("N");
            Subscription created;
            try
            {
                var r = await MaxioGateway.Run(() => _client.Subscriptions.CreateSubscription(
                    new R.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                PaymentCollectionMethod = method,
                                Reference = subRef
                            }
                        }
                    }, cancellationToken: ct));
                created = r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            }
            catch (MaxioUnknownOutcome)
            {
                // Settle: look it up by the reference we sent.
                created = await FindByReferenceAsync(subRef, ct)
                    ?? throw new BillingException(502, "The billing system did not confirm the subscription; none was created. Try again.");
            }
            return await ToDtoAsync(created, ct);
        }
        finally
        {
            try
            {
                _db.SubscriptionClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception e) { _log.LogError(e, "Could not release subscription claim for {Reference}", reference); }
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await MaxioGateway.Run(() => _client.Subscriptions.FindSubscription(
                new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct));
            return r.Subscription;
        }
        catch (MaxioRefusal e) when (e.Status == 404) { return null; }
        catch (MaxioUnknownOutcome) { return null; }
    }

    private async Task<IReadOnlyList<Subscription>> SubscriptionsOfAsync(Customer customer, CancellationToken ct)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await MaxioGateway.Run(() => _client.Subscriptions.ListSubscriptions(
                new R.Subscriptions.ListSubscriptionsRequest { CustomerId = customer.Id, Page = page, PerPage = PerPage }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Subscription).Where(s => s is not null)!);
            if (batch.Count < PerPage) return all;
        }
        throw new BillingException(503, "Could not read all of your subscriptions; try again later.");
    }

    private async Task<CollectionMethod> CollectionMethodAsync(CancellationToken ct)
    {
        var site = (await MaxioGateway.Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        // No card details: the first charge becomes an invoice the shopper owes.
        return site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    public async Task<SubscriptionDto> Get(string? userName, int id, CancellationToken requestCt)
    {
        userName = SafeUser(userName);
        using var cts = Bound(requestCt);
        var sub = await ReadOwnedAsync(userName, id, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    // ---- state transitions: write, remedy on a stated refusal, settle on unknown outcome

    private async Task<SubscriptionDto> TransitionAsync(
        string? userName, int id, CancellationToken requestCt,
        Func<CancellationToken, Task<Subscription>> write,
        Func<Subscription, bool> reached,
        Func<MaxioRefusal, Subscription, string?> refusal)
    {
        userName = SafeUser(userName);
        using var cts = Bound(requestCt);
        var ct = cts.Token;
        await ReadOwnedAsync(userName, id, ct);
        Subscription result;
        try { result = await write(ct); }
        catch (MaxioRefusal e) when (e.Status == 422)
        {
            // Remedy: re-read; if the work is already done answer with what was found.
            var now = await ReadAsync(id, ct);
            if (!reached(now)) throw new BillingException(409, refusal(e, now) ?? e.Message, e);
            result = now;
        }
        catch (MaxioUnknownOutcome)
        {
            var now = await ReadAsync(id, ct);
            if (!reached(now)) throw new BillingException(502, "The billing system did not confirm the change; it was not applied. Try again.");
            result = now;
        }
        return await ToDtoAsync(result, ct);
    }

    private static string StateText(Subscription s) => s.State?.Value ?? "unknown";

    public Task<SubscriptionDto> Pause(string? userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, ct,
            async t => (await MaxioGateway.Run(() => _client.SubscriptionStatus.PauseSubscription(
                new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t))).Subscription!,
            s => Is(s, SubscriptionState.OnHold),
            (e, s) => $"This subscription cannot be paused now (state: {StateText(s)}). {e.Message}");

    public Task<SubscriptionDto> Resume(string? userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, ct,
            async t => (await MaxioGateway.Run(() => _client.SubscriptionStatus.ResumeSubscription(
                new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t))).Subscription!,
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue),
            (e, s) => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded)
                ? "This subscription is canceled; restart it instead."
                : $"This subscription cannot be resumed (state: {StateText(s)}).");

    public Task<SubscriptionDto> Cancel(string? userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, ct,
            async t => (await MaxioGateway.Run(() => _client.SubscriptionStatus.CancelSubscription(
                new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t))).Subscription!,
            s => Is(s, SubscriptionState.Canceled),
            (e, s) => $"This subscription cannot be canceled (state: {StateText(s)}).");

    private Task<Subscription> ReactivateAsync(int id, CancellationToken t) =>
        MaxioGateway.Run(async () => (await _client.SubscriptionStatus.ReactivateSubscription(
            new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
            }, cancellationToken: t)).Subscription!);

    public Task<SubscriptionDto> Restart(string? userName, int id, CancellationToken ct) =>
        TransitionAsync(userName, id, ct,
            t => ReactivateAsync(id, t),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue),
            (e, s) => Is(s, SubscriptionState.OnHold)
                ? "This subscription is paused; resume it instead."
                : $"This subscription cannot be restarted (state: {StateText(s)}).");

    public async Task<SubscriptionDto> Switch(string? userName, int id, string? planHandle, CancellationToken requestCt)
    {
        userName = SafeUser(userName);
        using var cts = Bound(requestCt);
        var ct = cts.Token;
        var plan = await RequirePlanAsync(planHandle, ct);
        var sub = await ReadOwnedAsync(userName, id, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal)
            && Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            return await ToDtoAsync(sub, ct);

        Task<Subscription> Migrate() => MaxioGateway.Run(async () => (await _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new R.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                }
            }, cancellationToken: ct)).Subscription!);

        Subscription result;
        try { result = await Migrate(); }
        catch (MaxioRefusal e) when (e.Status == 422)
        {
            var now = await ReadAsync(id, ct);
            if (string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                && Is(now, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
                return await ToDtoAsync(now, ct);
            // Remedy: bring the subscription into a state the migration accepts, then send it once more.
            if (Is(now, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                await ReactivateAsync(id, ct);
            else if (Is(now, SubscriptionState.OnHold))
                await MaxioGateway.Run(() => _client.SubscriptionStatus.ResumeSubscription(
                    new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            else
                throw new BillingException(409, $"This subscription cannot be switched now (state: {StateText(now)}). {e.Message}", e);
            _log.LogWarning("Switch refused; subscription {Id} brought to a switchable state, retrying once", id);
            result = await Migrate();
        }
        catch (MaxioUnknownOutcome)
        {
            var now = await ReadAsync(id, ct);
            if (!string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                throw new BillingException(502, "The billing system did not confirm the plan change; it was not applied. Try again.");
            result = now;
        }
        return await ToDtoAsync(result, ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> UsageForDay(string? userName, int id, string? date, CancellationToken requestCt)
    {
        userName = SafeUser(userName);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required as YYYY-MM-DD.");
        using var cts = Bound(requestCt);
        var ct = cts.Token;
        await ReadOwnedAsync(userName, id, ct);

        var components = await MaxioGateway.Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = components.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .GroupBy(c => c!.ComponentId!.Value).Select(g => g.First()!).ToList();

        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var comp in metered)
        {
            decimal sum = 0;
            var done = false;
            for (var page = 1; page <= MaxPages && !done; page++)
            {
                var usages = await MaxioGateway.Run(() => _client.SubscriptionComponents.ListUsages(
                    new R.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(comp.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
                {
                    // until_date includes midnight of the next day: keep only records created on the chosen day.
                    if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day) continue;
                    sum += QuantityOf(u);
                }
                if (usages.Count < PerPage) done = true;
            }
            if (!done) response.Truncated = true;
            response.Components.Add(new UsageComponentDto { ComponentId = comp.ComponentId!.Value, Name = comp.Name, UnitName = comp.UnitName, Quantity = sum });
        }
        response.Total = response.Components.Sum(c => c.Quantity);
        return response;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ----------------------------------------------------------------- staff

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length > 60 ? s[..60] : s;
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw BillingException.BadRequest("name is required.");
        if (request.MonthlyPrice is not { } price || price < 0) throw BillingException.BadRequest("monthlyPrice is required and cannot be negative.");
        if (decimal.Round(price, 2) != price) throw BillingException.BadRequest("monthlyPrice can have at most 2 decimals.");
        if (request.BrandId is not { } brandId) throw BillingException.BadRequest("brandId is required.");
        var handle = Slug(request.Name);
        if (handle.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        using var cts = Bound(requestCt);
        var ct = cts.Token;

        var brand = await _brands.GetByIdAsync(brandId, ct);
        if (brand is null) throw BillingException.BadRequest($"brandId {brandId} is not a brand in the catalog.");

        var familyHandle = BrandHandlePrefix + brand.Id;

        // claim -> SDK calls (family, product); the claim is kept on success, released on failure
        var claim = new PlanClaim { Handle = handle };
        _db.PlanClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception e) when (e is DbUpdateException or ArgumentException) // the store refused the second claim (the in-memory store raises ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw BillingException.Conflict($"A plan with handle '{handle}' already exists or is being created.");
        }

        try
        {
            var family = await EnsureFamilyAsync(familyHandle, brand.Brand, ct);
            var cents = (long)(price * 100m);
            Product product;
            try
            {
                var created = await MaxioGateway.Run(() => _client.Products.CreateProduct(
                    new R.Products.CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = request.Name!.Trim(),
                                Description = string.IsNullOrWhiteSpace(request.Description) ? request.Name!.Trim() : request.Description!,
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false
                            }
                        }
                    }, cancellationToken: ct));
                product = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            }
            catch (MaxioUnknownOutcome)
            {
                try
                {
                    product = (await MaxioGateway.Run(() => _client.Products.ReadProductByHandle(
                        new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product
                        ?? throw new BillingException(502, "The plan was not created. Try again.");
                }
                catch (MaxioRefusal) { throw new BillingException(502, "The billing system did not confirm the plan; none was created. Try again."); }
            }
            return ToDto(product, await BrandNamesAsync());
        }
        catch
        {
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<ProductFamily> EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        async Task<ProductFamily?> Find()
        {
            var list = await MaxioGateway.Run(() => _client.ProductFamilies.ListProductFamilies(
                new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null && f.Handle == handle);
        }
        var existing = await Find();
        if (existing is not null) return existing;
        try
        {
            var r = await MaxioGateway.Run(() => _client.ProductFamilies.CreateProductFamily(
                new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
                }, cancellationToken: ct));
            return r.ProductFamily ?? throw new BillingException(502, "The billing system returned no brand family.");
        }
        catch (MaxioRefusal e) when (e.Status == 422)
        {
            // Remedy: another request may have just made it; look it up by handle.
            return await Find() ?? throw e;
        }
        catch (MaxioUnknownOutcome)
        {
            return await Find() ?? throw new BillingException(502, "The brand family was not confirmed. Try again.");
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken requestCt)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
            throw BillingException.BadRequest("currency is required as a 3-letter code.");
        if (request.Price is not { } price || price < 0) throw BillingException.BadRequest("price is required and cannot be negative.");

        using var cts = Bound(requestCt);
        var ct = cts.Token;

        Product product;
        try
        {
            product = (await MaxioGateway.Run(() => _client.Products.ReadProduct(
                new R.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product
                ?? throw BillingException.NotFound("Plan not found.");
        }
        catch (MaxioRefusal e) when (e.Status is 404 or 422) { throw BillingException.NotFound("Plan not found."); }
        if (product.ArchivedAt is not null) throw BillingException.NotFound("Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<ProductPricePoint?> FindPoint()
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var r = await MaxioGateway.Run(() => _client.ProductPricePoints.ListProductPricePoints(
                    new R.ProductPricePoints.ListProductPricePointsRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                var points = r.PricePoints ?? new List<ProductPricePoint>();
                var hit = points.FirstOrDefault(p => p.Id == pricePointId);
                if (hit is not null) return hit;
                if (points.Count < PerPage) return null;
            }
            return null;
        }

        var point = await FindPoint() ?? throw new BillingException(502, "Could not find the plan's default price point.");
        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline)
                       ?? point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        async Task<CurrencyPrice> Update(int currencyPriceId)
        {
            var u = await MaxioGateway.Run(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } }
                    }
                }, cancellationToken: ct));
            return u.CurrencyPrices?.FirstOrDefault(c => c.Id == currencyPriceId) ?? u.CurrencyPrices?.FirstOrDefault()
                   ?? throw new BillingException(502, "The billing system returned no currency price.");
        }

        CurrencyPrice result;
        try
        {
            if (existing?.Id is { } existingId)
            {
                // Already priced in this currency: change that price.
                result = await Update(existingId);
            }
            else
            {
                var created = await MaxioGateway.Run(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: ct));
                result = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                         ?? throw new BillingException(502, "The billing system returned no currency price.");
                // create takes whole units; a fractional price is set exactly with an update.
                if (decimal.Round(price) != price && result.Id is { } newId) result = await Update(newId);
            }
        }
        catch (MaxioUnknownOutcome)
        {
            var again = await FindPoint();
            result = again?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Price == (double)price)
                     ?? throw new BillingException(502, "The billing system did not confirm the currency price. Try again.");
        }
        return new CurrencyPriceDto { PlanId = planId, CurrencyPriceId = result.Id, Currency = result.Currency, Price = result.Price };
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken requestCt)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required as YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow)) throw BillingException.BadRequest("date must be in the future.");

        using var cts = Bound(requestCt);
        var ct = cts.Token;

        Subscription sub;
        try { sub = await ReadAsync(id, ct); }
        catch (MaxioRefusal e) when (e.Status is 404 or 422) { throw BillingException.NotFound("Subscription not found."); }
        if (Is(sub, SubscriptionState.Canceled, SubscriptionState.OnHold, SubscriptionState.Expired, SubscriptionState.TrialEnded, SubscriptionState.Unpaid))
            throw BillingException.Conflict($"A subscription in state '{StateText(sub)}' is not billed, so it has no next billing date to set.");

        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        try
        {
            await MaxioGateway.Run(() => _client.Subscriptions.UpdateSubscription(
                new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct));
        }
        catch (MaxioUnknownOutcome)
        {
            var check = await ReadAsync(id, ct);
            if (check.NextAssessmentAt is not { } n || DateOnly.FromDateTime(n.DateTime) != day)
                throw new BillingException(502, "The billing system did not confirm the date change. Try again.");
        }
        // Answer with what the provider now holds.
        return await ToDtoAsync(await ReadAsync(id, ct), ct);
    }
}
