using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing on top of Maxio (the system of record). Every Maxio call goes through <see cref="MaxioCaller"/>.</summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 20;
    private const int MaxUsagePages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCaller _caller;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioCaller caller, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _caller = caller;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    private sealed record OfferedPlan(Product Product, ProductFamily Family);

    /// <summary>The plans this app offers: non-archived products in the product families named after the shop's catalog brands.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated, string? Currency)> LoadOfferedAsync(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand.Trim().ToLowerInvariant()).ToHashSet();
        return await _caller.ReadAsync(async t =>
        {
            var site = await _client.Sites.ReadSite(cancellationToken: t);
            var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
            var plans = new List<OfferedPlan>();
            var truncated = false;
            foreach (var f in families.Select(x => x.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null && f.Name != null && brandNames.Contains(f.Name.Trim().ToLowerInvariant())))
            {
                var page = 1;
                while (true)
                {
                    var products = await _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = f!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: t);
                    plans.AddRange(products.Select(p => p.Product).Where(p => p?.Id != null && p.Handle != null && p.ArchivedAt == null)
                        .Select(p => new OfferedPlan(p!, f!)));
                    if (products.Count < PageSize) break;
                    if (++page > MaxPlanPages) { truncated = true; break; }
                }
            }
            return (plans, truncated, site.Site?.Currency);
        }, ct);
    }

    private static PlanDto ToDto(OfferedPlan p, string? currency) => new(
        p.Product.Id!.Value, p.Product.Handle!, p.Product.Name ?? p.Product.Handle!,
        (p.Product.PriceInCents ?? 0) / 100m, p.Product.PriceInCents ?? 0, currency,
        p.Product.Interval, p.Product.IntervalUnit?.Value, p.Family.Name!, p.Family.Id);

    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated, currency) = await LoadOfferedAsync(ct);
        return new PlansResponse(plans.Select(p => ToDto(p, currency)).ToList(), truncated);
    }

    private async Task<OfferedPlan> FindOfferedByHandleAsync(string handle, CancellationToken ct)
    {
        var (plans, _, _) = await LoadOfferedAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    private async Task<OfferedPlan> FindOfferedByIdAsync(int id, CancellationToken ct)
    {
        var (plans, _, _) = await LoadOfferedAsync(ct);
        return plans.FirstOrDefault(p => p.Product.Id == id) ?? throw new BillingException(404, $"Plan {id} is not offered.");
    }

    private Task<Site?> ReadSiteAsync(CancellationToken ct) =>
        _caller.ReadAsync(async t => (await _client.Sites.ReadSite(cancellationToken: t)).Site, ct);

    // ------------------------------------------------------- subscriptions

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id == null || s.State == null)
            throw new BillingException(502, "Billing provider returned an incomplete subscription.");
        if (s.BalanceInCents == null)
            throw new BillingException(502, "Billing provider did not report the subscription's balance.");
        return new SubscriptionDto(s.Id.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name, s.State.Value,
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private Task<Subscription> ReadSubAsync(int id, CancellationToken ct) =>
        _caller.ReadAsync(async t => (await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription
            ?? throw new BillingException(502, "Billing provider returned no subscription."), ct);

    /// <summary>Reads a subscription and checks it belongs to the caller (404 otherwise, so existence is not leaked).</summary>
    private async Task<Subscription> LoadOwnedAsync(int id, string user, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id, string user, CancellationToken ct) =>
        ToDto(await LoadOwnedAsync(id, user, ct));

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        async Task<int?> Lookup()
        {
            try
            {
                var c = await _caller.ReadAsync(async t => (await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t)).Customer, ct);
                return c?.Id;
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
        }

        var existing = await Lookup();
        if (existing != null) return existing.Value;

        var account = await _users.FindByNameAsync(user);
        if (string.IsNullOrWhiteSpace(account?.Email))
            throw new BillingException(400, "Your account has no email address, so it cannot be billed.");
        var email = account!.Email!;
        using var budget = MaxioCaller.NewWriteBudget();
        try
        {
            var created = await _caller.WriteAsync(async t => (await _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = email.Split('@')[0],
                        LastName = "Shopper",
                        Email = email,
                        Reference = user,
                    },
                },
            }, cancellationToken: t)).Customer, budget.Token);
            if (created?.Id != null) return created.Id.Value;
        }
        catch (Exception ex) when (ex is UnknownOutcomeException || (ex is BillingException b && b.StatusCode == 422))
        {
            // the customer may already exist (earlier attempt, another instance): re-read by reference
        }
        return await Lookup() ?? throw new BillingException(502, "Could not create the billing customer, try again.");
    }

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var plan = await FindOfferedByHandleAsync(planHandle.Trim(), ct);
        var handle = plan.Product.Handle!;
        var key = $"sub:{user}:{handle}";

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var reference = $"eshop:{user}:{handle}:{Guid.NewGuid():N}";
            if (await _claims.TryClaimAsync(key, reference))
                return await CreateSubscriptionClaimedAsync(user, handle, key, reference, ct);

            // another request holds the claim: wait for its result, settle it if abandoned
            var deadline = DateTime.UtcNow + MaxioCaller.WriteBudget;
            while (DateTime.UtcNow < deadline)
            {
                var claim = await _claims.GetAsync(key);
                if (claim == null) break; // released: take over
                if (claim.Status == MaxioWriteClaim.Done)
                {
                    var sub = await TryReadAsync(claim.ResultRef, ct);
                    if (sub != null && sub.State != SubscriptionState.Canceled
                        && string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
                        return ToDto(sub);
                    await _claims.ReleaseAsync(key); // cancelled or gone: a new subscribe is a new intent
                    break;
                }
                if (ClaimStore.IsAbandoned(claim))
                {
                    var found = await FindByReferenceAsync(claim.Reference, ct);
                    if (found?.Id != null)
                    {
                        await _claims.CompleteAsync(key, found.Id.Value.ToString(CultureInfo.InvariantCulture));
                        continue;
                    }
                    await _claims.ReleaseAsync(key);
                    break;
                }
                await Task.Delay(250, ct);
            }
        }
        throw new BillingException(409, "Another subscribe request for this plan is still being processed, try again.");
    }

    private async Task<Subscription?> TryReadAsync(string? resultRef, CancellationToken ct)
    {
        if (!int.TryParse(resultRef, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
        try { return await ReadSubAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _caller.ReadAsync(async t => (await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t)).Subscription, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<SubscriptionDto> CreateSubscriptionClaimedAsync(string user, string handle, string key, string reference, CancellationToken ct)
    {
        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            var site = await ReadSiteAsync(ct);
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            using var budget = MaxioCaller.NewWriteBudget();
            Subscription? sub;
            try
            {
                sub = (await _caller.WriteAsync(async t => await _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = method,
                        },
                    },
                }, cancellationToken: t), budget.Token)).Subscription;
            }
            catch (UnknownOutcomeException)
            {
                // the write may have landed: settle by re-reading with the reference we sent
                sub = await FindByReferenceAsync(reference, ct)
                    ?? throw new BillingException(503, "Could not confirm the subscription was created, try again.");
            }
            if (sub?.Id == null) throw new BillingException(502, "Billing provider returned no subscription.");
            await _claims.CompleteAsync(key, sub.Id.Value.ToString(CultureInfo.InvariantCulture));
            _logger.LogInformation("Subscription {SubscriptionId} created for plan {Plan} (claim {Claim})", sub.Id, handle, key);
            return ToDto(sub);
        }
        catch
        {
            // refused or not created: free the key for the next request
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    // --------------------------------------------------------- state changes

    private async Task<SubscriptionDto> ChangeStateAsync(int id, string user, Func<Subscription, bool> alreadyDone,
        Func<Subscription, string?> blocker, Func<CancellationToken, Task<Subscription?>> write, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, user, ct);
        if (alreadyDone(sub)) return ToDto(sub);
        var block = blocker(sub);
        if (block != null) throw new BillingException(409, block);

        using var budget = MaxioCaller.NewWriteBudget();
        try
        {
            var result = await _caller.WriteAsync(write, budget.Token);
            return ToDto(result ?? await ReadSubAsync(id, ct));
        }
        catch (Exception ex) when (ex is UnknownOutcomeException || ex is BillingException { StatusCode: 422 or 409 })
        {
            // a lost response, or a concurrent twin got there first: the end state decides
            var now = await ReadSubAsync(id, ct);
            if (alreadyDone(now)) return ToDto(now);
            if (ex is UnknownOutcomeException) throw new BillingException(503, "Could not confirm the change, check the subscription and retry.");
            throw;
        }
    }

    private static bool Active(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    public Task<SubscriptionDto> PauseAsync(int id, string user, CancellationToken ct) =>
        ChangeStateAsync(id, user, s => s.State == SubscriptionState.OnHold,
            s => Active(s) ? null : $"A subscription that is {s.State?.Value} cannot be paused.",
            async t => (await _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription, ct);

    public Task<SubscriptionDto> ResumeAsync(int id, string user, CancellationToken ct) =>
        ChangeStateAsync(id, user, Active,
            s => s.State == SubscriptionState.OnHold ? null : $"A subscription that is {s.State?.Value} cannot be resumed (cancelled ones are restarted).",
            async t => (await _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription, ct);

    public Task<SubscriptionDto> CancelAsync(int id, string user, CancellationToken ct) =>
        ChangeStateAsync(id, user, s => s.State == SubscriptionState.Canceled, _ => null,
            async t => (await _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Cancelled by the subscriber" } },
            }, new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }, t)).Subscription, ct);

    private async Task<Subscription?> ReactivateAsync(int id, CancellationToken t) =>
        (await _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
        }, cancellationToken: t)).Subscription;

    public Task<SubscriptionDto> RestartAsync(int id, string user, CancellationToken ct) =>
        ChangeStateAsync(id, user, Active,
            s => s.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted; this one is {s.State?.Value}.",
            t => ReactivateAsync(id, t), ct);

    public async Task<SubscriptionDto> SwitchAsync(int id, string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var target = (await FindOfferedByHandleAsync(planHandle.Trim(), ct)).Product.Handle!;
        var sub = await LoadOwnedAsync(id, user, ct);
        var onTarget = string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase);
        if (onTarget && sub.State != SubscriptionState.Canceled)
            return ToDto(sub); // already on the plan (e.g. a repeated request)

        using var budget = MaxioCaller.NewWriteBudget();
        try
        {
            if (!onTarget && Active(sub))
            {
                try { await MigrateAsync(id, target, true, budget.Token); }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    await MigrateAsync(id, target, false, budget.Token); // not eligible for a prorated migration
                }
            }
            else
            {
                if (!onTarget)
                    await _caller.WriteAsync(async t => await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                    }, cancellationToken: t), budget.Token);
                if (sub.State == SubscriptionState.Canceled)
                    await _caller.WriteAsync(t => ReactivateAsync(id, t), budget.Token);
            }
        }
        catch (UnknownOutcomeException) { /* settled by the re-read below */ }

        var now = await ReadSubAsync(id, ct);
        var ok = string.Equals(now.Product?.Handle, target, StringComparison.OrdinalIgnoreCase)
                 && (sub.State != SubscriptionState.Canceled || now.State != SubscriptionState.Canceled);
        if (!ok) throw new BillingException(409, "The subscription could not be switched to that plan.");
        return ToDto(now);
    }

    private Task<SubscriptionResponse> MigrateAsync(int id, string handle, bool preservePeriod, CancellationToken budget) =>
        _caller.WriteAsync(t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
        {
            SubscriptionId = id,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
            },
        }, cancellationToken: t), budget);

    // ----------------------------------------------------------------- usage

    public async Task<DayUsageResponse> UsageForDayAsync(int id, string user, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        var sub = await LoadOwnedAsync(id, user, ct);
        // Maxio's date filters are whole dates whose zone does not match the site-local timestamps it returns
        // (a usage at 04:14+05:00 is found under the previous date), so ask for the day either side of the picked
        // one and keep the records whose own (site-local) created_at falls on the picked day.
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);

        return await _caller.ReadAsync(async t =>
        {
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var result = new List<ComponentUsageDto>();
            var anyTruncated = false;
            foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
            {
                var usages = new List<UsageEntryDto>();
                var truncated = false;
                for (var page = 1; ; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: t);
                    usages.AddRange(batch.Select(b => b.Usage).Where(u => u?.CreatedAt != null && u.CreatedAt.Value.Date == day.Date).Select(u => new UsageEntryDto(u!.Id, u.Memo, QuantityOf(u.Quantity), u.CreatedAt)));
                    if (batch.Count < PageSize) break;
                    if (page >= MaxUsagePages) { truncated = true; break; }
                }
                anyTruncated |= truncated;
                result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, usages.Sum(u => u.Quantity), usages, truncated));
            }
            return new DayUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
        }, ct);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ----------------------------------------------------------------- admin

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool SameName(ProductFamily? f, string brand) =>
        f?.Id != null && string.Equals(f.Name?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<ProductFamily?> FindFamilyAsync(string brand, CancellationToken ct)
    {
        var families = await _caller.ReadAsync(async t => await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => SameName(f, brand));
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice == null || request.MonthlyPrice < 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be zero or more with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        var allBrands = await _brands.ListAsync(ct);
        var brand = allBrands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(request.Brand, out var bid) ? allBrands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand == null)
            throw new BillingException(400, $"Unknown brand '{request.Brand}'. Brands in the catalog: {string.Join(", ", allBrands.Select(b => b.Brand))}.");

        var name = request.Name.Trim();
        var cents = (long)decimal.Round(request.MonthlyPrice.Value * 100m);
        var familyHandle = Slug(brand.Brand);
        var productHandle = $"{familyHandle}-{Slug(name)}";
        var key = $"plan:{brand.Id}:{Slug(name)}";

        async Task<Product?> ExistingAsync()
        {
            try { return await _caller.ReadAsync(async t => (await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = productHandle }, cancellationToken: t)).Product, ct); }
            catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
        }
        async Task<PlanDto> ExistingDto(Product p)
        {
            if (p.PriceInCents != cents)
                throw new BillingException(409, $"Plan '{name}' already exists for brand '{brand.Brand}' with price {(p.PriceInCents ?? 0) / 100m}.");
            return ToDto(new OfferedPlan(p, p.ProductFamily ?? new ProductFamily { Name = brand.Brand }), (await ReadSiteAsync(ct))?.Currency);
        }

        var found = await ExistingAsync();
        if (found != null) return await ExistingDto(found);

        var claimed = await _claims.TryClaimAsync(key, productHandle);
        var deadline = DateTime.UtcNow + MaxioCaller.WriteBudget;
        while (!claimed)
        {
            // an identical request is running: wait for its result and answer the same success
            found = await ExistingAsync();
            if (found != null) return await ExistingDto(found);
            var claim = await _claims.GetAsync(key);
            if (claim == null || ClaimStore.IsAbandoned(claim))
            {
                await _claims.ReleaseAsync(key);
                claimed = await _claims.TryClaimAsync(key, productHandle);
                if (claimed) break;
            }
            if (DateTime.UtcNow > deadline)
                throw new BillingException(409, "The same plan is still being created, try again.");
            await Task.Delay(250, ct);
        }

        try
        {
            using var budget = MaxioCaller.NewWriteBudget();
            var family = await FindFamilyAsync(brand.Brand, ct);
            if (family == null)
            {
                try
                {
                    family = (await _caller.WriteAsync(async t => await _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand.Trim(), Handle = familyHandle } },
                    }, cancellationToken: t), budget.Token)).ProductFamily;
                }
                catch (Exception ex) when (ex is UnknownOutcomeException || ex is BillingException { StatusCode: 422 })
                {
                    family = await FindFamilyAsync(brand.Brand, ct)
                        ?? throw new BillingException(502, "Could not create the brand's product family.");
                }
            }
            if (family?.Id == null) throw new BillingException(502, "Billing provider returned no product family.");

            Product? product;
            try
            {
                product = (await _caller.WriteAsync(async t => await _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            Handle = productHandle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: t), budget.Token)).Product;
            }
            catch (UnknownOutcomeException)
            {
                product = await ExistingAsync() ?? throw new BillingException(503, "Could not confirm the plan was created, try again.");
            }
            if (product?.Id == null) throw new BillingException(502, "Billing provider returned no plan.");
            await _claims.CompleteAsync(key, product.Id.Value.ToString(CultureInfo.InvariantCulture));
            return ToDto(new OfferedPlan(product, family), (await ReadSiteAsync(ct))?.Currency);
        }
        catch
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
        if (request.Price == null || request.Price < 0 || decimal.Round(request.Price.Value, 2) != request.Price)
            throw new BillingException(400, "price must be zero or more with at most 2 decimals.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var price = request.Price.Value;

        await FindOfferedByIdAsync(planId, ct);
        var site = await ReadSiteAsync(ct);
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the shop's primary currency; set the plan's price instead.");
        IReadOnlyList<string> allowed = site?.NonPrimaryCurrencies ?? [];
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Currency '{currency}' is not enabled on the billing site. Available: {string.Join(", ", allowed)}.");

        var product = await _caller.ReadAsync(async t => (await _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product, ct);
        var ppId = product?.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<CurrencyPrice?> ReadCurrency()
        {
            var pp = await _caller.ReadAsync(async t => (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = ppId,
                CurrencyPrices = true,
            }, cancellationToken: t)).PricePoint, ct) ?? throw new BillingException(502, "Billing provider returned no price point.");
            return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
        }

        var existing = await ReadCurrency();
        using var budget = MaxioCaller.NewWriteBudget();
        if (existing?.Id == null)
        {
            try
            {
                await _caller.WriteAsync(async t => await _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: t), budget.Token);
            }
            catch (UnknownOutcomeException) { /* settled by the re-read below */ }
            existing = await ReadCurrency();
        }
        if (existing?.Id != null && (decimal?)existing.Price != price)
        {
            try
            {
                await _caller.WriteAsync(async t => await _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }] },
                }, cancellationToken: t), budget.Token);
            }
            catch (UnknownOutcomeException) { /* settled by the re-read below */ }
        }

        var final = await ReadCurrency();
        if (final?.Price == null || (decimal)final.Price.Value != price)
            throw new BillingException(502, "Could not confirm the currency price was saved, try again.");
        return new CurrencyPriceDto(planId, currency, (decimal)final.Price.Value);
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        Subscription sub;
        try { sub = await ReadSubAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!Active(sub) || sub.NextAssessmentAt == null)
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed, so it has no next billing date.");

        var current = sub.NextAssessmentAt.Value;
        var instant = new DateTimeOffset(day.Date + current.TimeOfDay, current.Offset);
        if (instant <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");
        if (instant.Date == current.Date) return ToDto(sub); // already set

        using var budget = MaxioCaller.NewWriteBudget();
        try
        {
            await _caller.WriteAsync(async t => await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = instant } },
            }, cancellationToken: t), budget.Token);
        }
        catch (UnknownOutcomeException) { /* settled by the re-read below */ }

        var now = await ReadSubAsync(id, ct);
        var landed = now.NextAssessmentAt?.Date == instant.Date || now.CurrentPeriodEndsAt?.Date == instant.Date;
        if (!landed) throw new BillingException(502, "Could not confirm the next billing date was changed, try again.");
        return ToDto(now);
    }
}
