using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, string Brand);

public record OfferedPlans(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid,
    long BalanceInCents, DateTimeOffset? NextBillingAt, string? Message = null);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, IReadOnlyList<UsageEntryDto> Entries);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

/// <summary>All the billing rules; endpoints are thin wrappers over this.</summary>
public class BillingService
{
    public const string CUSTOMER_REFERENCE_PREFIX = "eshop:";
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioGateway _gw;
    private readonly WriteClaims _claims;
    private readonly IRepository<CatalogBrand> _brands;

    public BillingService(MaxioGateway gw, WriteClaims claims, IRepository<CatalogBrand> brands)
    {
        _gw = gw;
        _claims = claims;
        _brands = brands;
    }

    private static string? Errs(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    // ---------------------------------------------------------------- plans (F1)

    /// <summary>
    /// The plans this shop offers: non-archived Maxio products, in a product family named like a catalog brand,
    /// that do not require a card. This is the set every plan handle/id a caller supplies is checked against.
    /// </summary>
    public async Task<OfferedPlans> GetOfferedPlansAsync(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var batch = await _gw.ReadRaw("ListProducts",
                (o, t) => _gw.Client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, o, t), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt != null || p.RequireCreditCard == true || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                var brand = brandNames.FirstOrDefault(b => string.Equals(b, p.ProductFamily?.Name, StringComparison.OrdinalIgnoreCase));
                if (brand == null) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, brand));
            }
            if (batch.Count < PerPage) break;
        }
        return new OfferedPlans(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(Func<PlanDto, bool> match, string what, CancellationToken ct)
    {
        var offered = await GetOfferedPlansAsync(ct);
        var plan = offered.Plans.FirstOrDefault(match);
        if (plan != null) return plan;
        if (offered.Truncated)
            throw new BillingException(502, "The plan list could not be read completely; try again later.");
        throw new BillingException(404, $"{what} is not a plan offered by this shop.");
    }

    // ---------------------------------------------------------------- ownership

    public static string ReferenceFor(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new BillingException(401, "The token carries no user name.");
        return CUSTOMER_REFERENCE_PREFIX + userName.Trim().ToLowerInvariant();
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await _gw.ReadRaw("ReadSubscription",
            (o, t) => _gw.Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, o, t), ct);
        return r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; a miss and a foreign id both answer 404.</summary>
    public async Task<Subscription> GetOwnedAsync(string? userName, int id, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(Subscription s, params string[] states) =>
        s.State != null && states.Contains(s.State.Value);

    // ---------------------------------------------------------------- subscribe (F2)

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "A plan handle is required.");
        var plan = await RequireOfferedPlanAsync(
            p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal), $"Plan '{planHandle}'", ct);

        var claimKey = $"sub:{reference}:{plan.Handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "A subscription to this plan is already being created.");
        try
        {
            var site = (await _gw.ReadRaw("ReadSite", (o, t) => _gw.Client.Sites.ReadSite(o, t), ct)).Site;
            // No card is collected, so Maxio must bill by invoice instead of charging a card.
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customerId = await GetOrCreateCustomerAsync(reference, userName!.Trim(), ct);

            var attemptRef = "eshop-" + Guid.NewGuid().ToString("N");
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = attemptRef
                }
            };
            Subscription created;
            try
            {
                created = (await _gw.Write<SubscriptionResponse, CreateSubscriptionError>("CreateSubscription",
                    (o, t) => _gw.Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = body }, o, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct)).Subscription
                    ?? throw new BillingException(502, "The billing provider returned no subscription.");
            }
            catch (BillingOutcomeUnknownException)
            {
                // The write may have landed: look it up by the reference sent with it.
                created = await FindByReferenceAsync(attemptRef, ct)
                    ?? throw new BillingOutcomeUnknownException("The subscription may or may not have been created; check your subscriptions before retrying.");
            }
            return await ToDtoAsync(await ReadSubscriptionAsync(created.Id!.Value, ct), ct);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _gw.Read<SubscriptionResponse, FindSubscriptionError>("FindSubscription",
                (o, t) => _gw.Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, o, t),
                _ => null, ct)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _gw.ReadRaw("ReadCustomerByReference",
                (o, t) => _gw.Client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, o, t), ct);
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> GetOrCreateCustomerAsync(string reference, string userName, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;

        var claimKey = "cust:" + reference;
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            // Another request is creating this customer; wait for it to appear.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindCustomerAsync(reference, ct);
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "Your billing profile is being created; try again shortly.");
        }
        try
        {
            existing = await FindCustomerAsync(reference, ct);
            if (existing != null) return existing.Value;

            var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
            var body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Shopper",
                    Email = userName,
                    Reference = reference
                }
            };
            try
            {
                var r = await _gw.Write<CustomerResponse, CreateCustomerError>("CreateCustomer",
                    (o, t) => _gw.Client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = body }, o, t),
                    e => e.TryGetCustomerErrorResponse1(out var c) ? System.Text.Json.JsonSerializer.Serialize(c.Errors) : null, ct);
                return r.Customer.Id ?? throw new BillingException(502, "The billing provider returned no customer id.");
            }
            catch (BillingOutcomeUnknownException)
            {
                return await FindCustomerAsync(reference, ct)
                    ?? throw new BillingOutcomeUnknownException("Your billing profile may or may not have been created; try again.");
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- subscription page (F3)

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int id, CancellationToken ct)
        => await ToDtoAsync(await GetOwnedAsync(userName, id, ct), ct);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct, string? message = null)
    {
        // Unknown is not "owes nothing": a missing balance can not be turned into paid = true.
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "The billing provider did not report a balance for this subscription.");
        var paid = sub.BalanceInCents.Value == 0 && !await HasOpenInvoiceAsync(sub.Id!.Value, ct);
        return new SubscriptionDto(sub.Id!.Value, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name, paid,
            sub.BalanceInCents.Value, sub.NextAssessmentAt, message);
    }

    private async Task<bool> HasOpenInvoiceAsync(int subscriptionId, CancellationToken ct)
    {
        var site = (await _gw.ReadRaw("ReadSite", (o, t) => _gw.Client.Sites.ReadSite(o, t), ct)).Site;
        if (site.RelationshipInvoicingEnabled != true) return false;
        for (var page = 1; page <= 20; page++)
        {
            var r = await _gw.ReadRaw("ListInvoices", (o, t) => _gw.Client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage
            }, o, t), ct);
            if (r.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0))
                return true;
            if (r.Invoices.Count < PerPage) return false;
        }
        // Cap reached with no answer: do not claim "paid".
        throw new BillingException(502, "The invoices could not be read completely; try again later.");
    }

    // ---------------------------------------------------------------- state changes (F4, F5)

    private async Task<SubscriptionDto> SettleAsync(Subscription before, Func<Task> write, Func<Subscription, bool> reached, string? message, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (BillingOutcomeUnknownException)
        {
            // The write may have landed: the state Maxio holds now says whether it did.
            var now = await ReadSubscriptionAsync(before.Id!.Value, ct);
            if (!reached(now))
                throw new BillingOutcomeUnknownException("The change may or may not have been applied; check the subscription before retrying.");
        }
        return await ToDtoAsync(await ReadSubscriptionAsync(before.Id!.Value, ct), ct, message);
    }

    public async Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(userName, id, ct);
        if (!Is(sub, "active", "trialing"))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} can not be paused.");
        if (sub.NextAssessmentAt != null && sub.NextAssessmentAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription can not be paused within 24 hours of its next billing date.");
        return await SettleAsync(sub, () => _gw.Write<SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
            (o, t) => _gw.Client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, o, t),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct),
            s => Is(s, "on_hold"), null, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(userName, id, ct);
        if (!Is(sub, "on_hold"))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not paused.");
        return await SettleAsync(sub, () => _gw.Write<SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
            (o, t) => _gw.Client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, o, t),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct),
            s => !Is(s, "on_hold"),
            "Resuming after the renewal date bills immediately.", ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(userName, id, ct);
        if (Is(sub, "canceled"))
            throw new BillingException(409, "The subscription is already cancelled.");
        return await SettleAsync(sub, () => _gw.Write<SubscriptionResponse, CancelSubscriptionError>("CancelSubscription",
            (o, t) => _gw.Client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, o, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? System.Text.Json.JsonSerializer.Serialize(c) : null, ct),
            s => Is(s, "canceled"), null, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken ct)
    {
        var sub = await GetOwnedAsync(userName, id, ct);
        if (!Is(sub, "canceled"))
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        var claimKey = "restart:" + id;
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "A restart of this subscription is already in progress.");
        try
        {
            var body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true };
            return await SettleAsync(sub, () => _gw.Write<SubscriptionResponse, ReactivateSubscriptionError>("ReactivateSubscription",
                (o, t) => _gw.Client.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, o, t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct),
                s => !Is(s, "canceled"), null, ct);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- switch (F6)

    public async Task<SubscriptionDto> SwitchAsync(string? userName, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "A plan handle is required.");
        var sub = await GetOwnedAsync(userName, id, ct);
        var target = await RequireOfferedPlanAsync(
            p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal), $"Plan '{planHandle}'", ct);
        if (string.Equals(sub.Product?.Handle, target.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on this plan.");

        var claimKey = "switch:" + id;
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "A plan switch for this subscription is already in progress.");
        try
        {
            Func<Task> write;
            if (Is(sub, "active", "trialing"))
            {
                var body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = target.Handle, PreservePeriod = true }
                };
                write = () => _gw.Write<SubscriptionResponse, MigrateSubscriptionProductError>("MigrateSubscriptionProduct",
                    (o, t) => _gw.Client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest { SubscriptionId = id, Body = body }, o, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct);
            }
            else
            {
                // Migration refuses every state but active/trialing (e.g. cancelled), so change the product directly.
                var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target.Handle } };
                write = () => _gw.Write<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                    (o, t) => _gw.Client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, o, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct);
            }
            await SettleAsync(sub, write, s => string.Equals(s.Product?.Handle, target.Handle, StringComparison.Ordinal), null, ct);

            var after = await ReadSubscriptionAsync(id, ct);
            if (!string.Equals(after.Product?.Handle, target.Handle, StringComparison.Ordinal))
                throw new BillingException(409, "The billing provider did not move the subscription to the new plan.");
            return await ToDtoAsync(after, ct);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- usage (F7)

    public async Task<UsageDayDto> GetUsageAsync(string? userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date query parameter is required, as YYYY-MM-DD.");
        await GetOwnedAsync(userName, id, ct);

        var comps = await _gw.ReadRaw("ListSubscriptionComponents",
            (o, t) => _gw.Client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, o, t), ct);
        var metered = comps.Select(c => c.Component)
            .Where(c => c != null && c.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null)
            .ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var c in metered)
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var batch = await _gw.ReadRaw("ListUsages", (o, t) => _gw.Client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage
                }, o, t), ct);
                entries.AddRange(batch.Select(b => new UsageEntryDto(b.Usage.Id, QuantityText(b.Usage.Quantity), b.Usage.Memo, b.Usage.CreatedAt)));
                if (batch.Count < PerPage) break;
            }
            result.Add(new ComponentUsageDto(c!.ComponentId, c.Name, entries));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string? QuantityText(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return q.TryGetString(out var s) ? s : null;
    }

    // ---------------------------------------------------------------- admin: plans (F8)

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "A brand is required.");

        var catalogBrand = (await _brands.ListAsync(ct))
            .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw new BillingException(400, $"'{brand}' is not a brand in the shop's catalog.");
        var cents = decimal.Round(monthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents != monthlyPrice.Value * 100m) throw new BillingException(400, "The price can have at most two decimals.");

        var handle = Slug(catalogBrand.Brand + "-" + name);
        var claimKey = $"plan:{catalogBrand.Brand.ToLowerInvariant()}:{name.Trim().ToLowerInvariant()}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "This plan is already being created.");
        try
        {
            var existing = await FindProductByHandleAsync(handle, ct);
            if (existing != null) throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

            var familyId = await GetOrCreateFamilyAsync(catalogBrand.Brand, ct);
            var body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Description = name.Trim(),
                    PriceInCents = (long)cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = handle,
                    RequireCreditCard = false
                }
            };
            Product product;
            try
            {
                product = (await _gw.Write<ProductResponse, CreateProductError>("CreateProduct",
                    (o, t) => _gw.Client.Products.CreateProduct(new CreateProductRequest { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Body = body }, o, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct)).Product;
            }
            catch (BillingOutcomeUnknownException)
            {
                product = await FindProductByHandleAsync(handle, ct)
                    ?? throw new BillingOutcomeUnknownException("The plan may or may not have been created; check the plan list before retrying.");
            }
            return new PlanDto(product.Id!.Value, product.Handle ?? handle, product.Name, product.Description,
                (product.PriceInCents ?? (long)cents) / 100m, catalogBrand.Brand);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _gw.ReadRaw("ReadProductByHandle",
                (o, t) => _gw.Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, o, t), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int?> FindFamilyAsync(string brand, CancellationToken ct)
    {
        var families = await _gw.ReadRaw("ListProductFamilies",
            (o, t) => _gw.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), o, t), ct);
        return families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task<int> GetOrCreateFamilyAsync(string brand, CancellationToken ct)
    {
        var id = await FindFamilyAsync(brand, ct);
        if (id != null) return id.Value;
        var body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } };
        try
        {
            var r = await _gw.Write<ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
                (o, t) => _gw.Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest { Body = body }, o, t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct);
            return r.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
        }
        catch (BillingOutcomeUnknownException)
        {
            return await FindFamilyAsync(brand, ct)
                ?? throw new BillingOutcomeUnknownException("The brand's product family may or may not have been created; try again.");
        }
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    // ---------------------------------------------------------------- admin: currency price (F9)

    public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string Role);

    public async Task<IReadOnlyList<CurrencyPriceDto>> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(400, "A three-letter currency code is required.");
        if (price == null || price <= 0)
            throw new BillingException(400, "A price above zero is required.");
        var code = currency.Trim().ToUpperInvariant();

        await RequireOfferedPlanAsync(p => p.Id == planId, $"Plan {planId}", ct);

        var site = (await _gw.ReadRaw("ReadSite", (o, t) => _gw.Client.Sites.ReadSite(o, t), ct)).Site;
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is not a secondary currency of the billing site.");

        var product = (await _gw.ReadRaw("ReadProduct",
            (o, t) => _gw.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, o, t), ct)).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price.");

        var claimKey = $"ccy:{planId}:{code}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "This currency price is already being set.");
        try
        {
            var pp = (await _gw.ReadRaw("ReadProductPricePoint", (o, t) => _gw.Client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, o, t), ct)).PricePoint;
            var existing = (pp.CurrencyPrices ?? []).Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();

            var roles = new List<CurrencyPriceRole> { CurrencyPriceRole.Baseline };
            if ((pp.TrialPriceInCents ?? 0) > 0) roles.Add(CurrencyPriceRole.Trial);

            if (existing.Count > 0)
            {
                var body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = existing.Where(c => c.Id != null)
                        .Select(c => new UpdateCurrencyPrice { Id = c.Id!.Value, Price = (double)price.Value }).ToList()
                };
                await Settle(() => _gw.Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices",
                    (o, t) => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest { ProductPricePointId = pricePointId, Body = body }, o, t),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? (m.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : null, ct));
            }
            else
            {
                var body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = roles.Select(r => new CreateProductCurrencyPrice
                    {
                        Currency = code,
                        Price = (int)decimal.Round(price.Value, 0, MidpointRounding.AwayFromZero),
                        Role = r
                    }).ToList()
                };
                await Settle(() => _gw.Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>("CreateProductCurrencyPrices",
                    (o, t) => _gw.Client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest { ProductPricePointId = pricePointId, Body = body }, o, t),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? (m.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : null, ct));

                // The create call takes whole units; apply the exact amount where it has decimals.
                if (price.Value != decimal.Truncate(price.Value))
                {
                    var created = (await ReadPricePointAsync(planId, pricePointId, ct)).CurrencyPrices ?? [];
                    var upd = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = created.Where(c => c.Id != null && string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                            .Select(c => new UpdateCurrencyPrice { Id = c.Id!.Value, Price = (double)price.Value }).ToList()
                    };
                    await Settle(() => _gw.Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices",
                        (o, t) => _gw.Client.ProductPricePoints.UpdateProductCurrencyPrices(
                            new UpdateProductCurrencyPricesRequest { ProductPricePointId = pricePointId, Body = upd }, o, t),
                        e => e.TryGetErrorArrayMapResponse1(out var m) ? (m.Errors == null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors)) : null, ct));
                }
            }

            var after = (await ReadPricePointAsync(planId, pricePointId, ct)).CurrencyPrices ?? [];
            var mine = after.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0)
                throw new BillingOutcomeUnknownException("The currency price could not be confirmed at the billing provider.");
            return mine.Select(c => new CurrencyPriceDto(planId, code, (decimal)(c.Price ?? 0), c.Role?.Value ?? "")).ToList();
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }

        // An unknown outcome is settled by the confirming re-read after the writes.
        static async Task Settle(Func<Task> write)
        {
            try { await write(); }
            catch (BillingOutcomeUnknownException) { }
        }
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int pricePointId, CancellationToken ct)
        => (await _gw.ReadRaw("ReadProductPricePoint", (o, t) => _gw.Client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, o, t), ct)).PricePoint;

    // ---------------------------------------------------------------- admin: next billing date (F10)

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateTimeOffset? date, CancellationToken ct)
    {
        if (date == null) throw new BillingException(400, "A next billing date is required.");
        if (date.Value <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!Is(sub, "active", "trialing"))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not billed again, so it has no next billing date to set.");

        var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = date } };
        try
        {
            await _gw.Write<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                (o, t) => _gw.Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, o, t),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null, ct);
        }
        catch (BillingOutcomeUnknownException)
        {
            // settled by the re-read below
        }

        var after = await ReadSubscriptionAsync(id, ct);
        var landed = after.NextAssessmentAt != null && Math.Abs((after.NextAssessmentAt.Value - date.Value).TotalHours) < 24;
        if (!landed)
            throw new BillingOutcomeUnknownException("The billing provider did not confirm the new next billing date.");
        var message = after.PaymentCollectionMethod?.Value == "automatic"
            ? "The card on file is charged on that date."
            : "An invoice is issued on that date; payment is not collected automatically.";
        return await ToDtoAsync(after, ct, message);
    }
}
