using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). A plan is a Maxio product; its brand is the
/// Maxio product family "eshop-brand-{CatalogBrand.Id}". A subscription belongs to the shopper whose JWT
/// name equals the Maxio customer's reference.
/// </summary>
public class MaxioBillingService
{
    public const string BRAND_HANDLE_PREFIX = "eshop-brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PLAN_PAGES = 50;
    private const int MAX_USAGE_PAGES = 50;
    private const int MAX_INVOICE_PAGES = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansAsync(ct);
        return new ListPlansResponse(plans, truncated);
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlansAsync(CancellationToken ct)
    {
        var brandIds = (await _brands.ListAsync(ct)).Select(b => b.Id).ToHashSet();
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PLAN_PAGES) { truncated = true; break; }
            var p0 = page;
            var batch = await Call(t => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = p0, PerPage = PAGE_SIZE }, cancellationToken: t), ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt != null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                var brandId = BrandIdOf(p.ProductFamily?.Handle);
                if (brandId == null || !brandIds.Contains(brandId.Value)) continue;
                plans.Add(ToPlanDto(p, brandId));
            }
            if (batch.Count < PAGE_SIZE) break;
        }
        return (plans, truncated);
    }

    private static int? BrandIdOf(string? familyHandle)
    {
        if (familyHandle == null || !familyHandle.StartsWith(BRAND_HANDLE_PREFIX, StringComparison.Ordinal)) return null;
        return int.TryParse(familyHandle.AsSpan(BRAND_HANDLE_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static PlanDto ToPlanDto(Product p, int? brandId) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0, p.Interval,
            p.IntervalUnit?.Value, brandId, p.ProductFamily?.Name);

    private async Task<PlanDto> OfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await OfferedPlansAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanAsync(planHandle, ct);
        if (!MailAddress.TryCreate(user, out var mail))
            throw new BillingException(422, "The signed-in user name must be an e-mail address to subscribe.");

        var claim = $"sub:{user.ToLowerInvariant()}:{plan.Handle}";
        await _claims.ClaimAsync(claim, ct);
        try
        {
            var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
            var customerId = await EnsureCustomerAsync(user, mail, ct);

            var existing = await ListCustomerSubscriptionsAsync(customerId, ct);
            if (existing.Any(s => s.Product?.Handle == plan.Handle && !IsEnded(s.State)))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            try
            {
                var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                    t => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            }
                        }
                    }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
                return await ToDtoAsync(sub, ct);
            }
            catch (OutcomeUnknownException ex)
            {
                // The write may have landed: settle by re-reading the customer's subscriptions.
                var found = (await ListCustomerSubscriptionsAsync(customerId, ct))
                    .FirstOrDefault(s => s.Product?.Handle == plan.Handle && !IsEnded(s.State));
                if (found == null) throw new OutcomeUnknownException(ex);
                return await ToDtoAsync(found, ct);
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claim);
        }
    }

    private static bool IsEnded(SubscriptionState? s) => s == SubscriptionState.Canceled || s == SubscriptionState.Expired;

    private async Task<int> EnsureCustomerAsync(string user, MailAddress mail, CancellationToken ct)
    {
        try
        {
            var found = await Call(t => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            if (found.Customer.Id is int id) return id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404 && ex is not OutcomeUnknownException)
        {
            // not a customer yet
        }

        var local = mail.User.Split('.', '_', '-', '+')[0];
        var first = local.Length > 0 ? char.ToUpperInvariant(local[0]) + local[1..] : "Shopper";
        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(
                t => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first,
                            LastName = "Shopper",
                            Email = mail.Address,
                            Reference = user,
                        }
                    }
                }, cancellationToken: t), ct,
                e => e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
        }
        catch (OutcomeUnknownException ex)
        {
            var found = await Call(t => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            return found.Customer.Id ?? throw new OutcomeUnknownException(ex);
        }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Call(t => _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
        return list.Select(r => r.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    // ---------------------------------------------------------- read / state

    private async Task<Subscription> OwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw NotFound(id);
        return sub;
    }

    private static BillingException NotFound(int id) => new(404, $"Subscription {id} was not found.");

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await Call(t => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription
                ?? throw NotFound(id);
        }
        catch (BillingException ex) when (ex.StatusCode == 404 && ex is not OutcomeUnknownException)
        {
            throw NotFound(id);
        }
    }

    public async Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        await ToDtoAsync(await OwnedAsync(user, id, ct), ct);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var due = 0m;
        var truncated = false;
        if (sub.Id is int id)
        {
            for (var page = 1; ; page++)
            {
                if (page > MAX_INVOICE_PAGES) { truncated = true; break; }
                var p0 = page;
                var invoices = (await Call(t => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = id,
                    Status = InvoiceStatus.Open,
                    Page = p0,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t), ct)).Invoices;
                foreach (var inv in invoices)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) due += d;
                if (invoices.Count < PAGE_SIZE) break;
            }
        }
        var balance = sub.BalanceInCents ?? 0;
        // Never claim "paid" from an incomplete read of the open invoices.
        var paid = balance <= 0 && due <= 0 && !truncated;
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name, paid, balance,
            sub.NextAssessmentAt, sub.CurrentPeriodEndsAt, truncated);
    }

    private async Task<SubscriptionDto> StateWriteAsync(string user, int id, Func<Subscription, string?> precondition,
        Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> applied, CancellationToken ct)
    {
        var current = await OwnedAsync(user, id, ct);
        var refusal = precondition(current);
        if (refusal != null) throw new BillingException(409, refusal);
        try
        {
            var result = await write(ct);
            return await ToDtoAsync(result.Subscription ?? await ReadAsync(id, ct), ct);
        }
        catch (OutcomeUnknownException ex)
        {
            var after = await ReadAsync(id, ct);
            if (!applied(after)) throw new OutcomeUnknownException(ex);
            return await ToDtoAsync(after, ct);
        }
    }

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        StateWriteAsync(user, id,
            s => s.State == SubscriptionState.OnHold ? "The subscription is already paused." :
                 IsEnded(s.State) ? "A cancelled subscription cannot be paused." : null,
            t => Call<SubscriptionResponse, PauseSubscriptionError>(
                x => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                t, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null),
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        StateWriteAsync(user, id,
            s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            t => Call<SubscriptionResponse, ResumeSubscriptionError>(
                x => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                t, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null),
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        StateWriteAsync(user, id,
            s => IsEnded(s.State) ? "The subscription is already cancelled." : null,
            t => Call<SubscriptionResponse, CancelSubscriptionError>(
                x => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                t, e => e.TryGetCancelSubscriptionErrorResponse(out var b)
                    ? (b.TryGetErrorListResponse1(out var l) ? Join(l) : JsonSerializer.Serialize(b)) : null),
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        StateWriteAsync(user, id,
            s => s.State == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted.",
            t => Reactivate(id, t),
            s => s.State != SubscriptionState.Canceled, ct);

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken ct) =>
        Call<SubscriptionResponse, ReactivateSubscriptionError>(
            t => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(false) },
            }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);

    // ---------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        var current = await OwnedAsync(user, id, ct);
        var plan = await OfferedPlanAsync(planHandle, ct);
        if (current.Product?.Handle == plan.Handle)
            throw new BillingException(409, "The subscription is already on that plan.");

        var claim = $"switch:{id}";
        await _claims.ClaimAsync(claim, ct);
        try
        {
            var wasCanceled = IsEnded(current.State);
            try
            {
                if (!wasCanceled)
                {
                    var migrated = await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                        t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = false }
                            }
                        }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                    return await ToDtoAsync(migrated.Subscription ?? await ReadAsync(id, ct), ct);
                }

                await Call<SubscriptionResponse, UpdateSubscriptionError>(
                    t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                try
                {
                    var restarted = await Reactivate(id, ct);
                    return await ToDtoAsync(restarted.Subscription ?? await ReadAsync(id, ct), ct);
                }
                catch (BillingException ex) when (ex is not OutcomeUnknownException)
                {
                    throw new BillingException(ex.StatusCode == 404 ? 422 : ex.StatusCode,
                        $"The subscription is now on '{plan.Handle}' but could not be restarted: {ex.Message}", ex);
                }
            }
            catch (OutcomeUnknownException ex)
            {
                var after = await ReadAsync(id, ct);
                if (after.Product?.Handle != plan.Handle || (wasCanceled && IsEnded(after.State)))
                    throw new OutcomeUnknownException(ex);
                return await ToDtoAsync(after, ct);
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claim);
        }
    }

    // ---------------------------------------------------------- usage

    public async Task<UsageForDayResponse> UsageAsync(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, in the form YYYY-MM-DD.");
        await OwnedAsync(user, id, ct);

        var components = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var since = new DateTimeOffset(day.AddDays(-2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        var truncated = false;

        foreach (var c in components.Select(r => r.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_USAGE_PAGES) { truncated = true; break; }
                var p0 = page;
                var batch = await Call(t => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p0,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // The usage's own offset is the site's: its local calendar date is the usage's day.
                    if (u.CreatedAt is not DateTimeOffset at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, at, QuantityOf(u.Quantity), u.Memo));
                }
                if (batch.Count < PAGE_SIZE) break;
            }
            result.Add(new ComponentUsageDto(componentId, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageForDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is not decimal price || price < 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice is required: zero or more, with at most 2 decimals.");
        if (request.BrandId is not int brandId) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId, ct)
            ?? throw new BillingException(422, $"Brand {brandId} is not a brand in the shop's catalog.");

        var claim = $"plan:{brandId}:{name.ToLowerInvariant()}";
        await _claims.ClaimAsync(claim, ct);
        try
        {
            var familyHandle = BRAND_HANDLE_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);
            await EnsureFamilyAsync(familyHandle, brand.Brand, ct);
            var cents = (long)decimal.Round(price * 100, 0);
            try
            {
                var created = await Call<ProductResponse, CreateProductError>(
                    t => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = PlanHandleFor(brandId, name),
                                Description = name,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
                return ToPlanDto(created.Product, brandId);
            }
            catch (OutcomeUnknownException ex)
            {
                var (plans, _) = await OfferedPlansAsync(ct);
                var found = plans.FirstOrDefault(p => p.BrandId == brandId && p.Name == name && p.PriceInCents == cents);
                if (found == null) throw new OutcomeUnknownException(ex);
                return found;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claim);
        }
    }

    /// <summary>A stable handle from brand and name, so a plan always has the handle shoppers subscribe by.</summary>
    private static string PlanHandleFor(int brandId, string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        slug = string.Join('-', slug.Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-');
        return $"plan-{brandId.ToString(CultureInfo.InvariantCulture)}-{(slug.Length == 0 ? "plan" : slug)}";
    }

    private async Task EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        async Task<bool> Exists() =>
            (await Call(t => _client.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct))
            .Any(f => f.ProductFamily?.Handle == handle);

        if (await Exists()) return;
        try
        {
            await Call<ProductFamilyResponse, CreateProductFamilyError>(
                t => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle }
                    }
                }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
        }
        catch (OutcomeUnknownException ex)
        {
            if (!await Exists()) throw new OutcomeUnknownException(ex);
        }
    }

    public async Task<PlanCurrencyPricesResponse> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
        if (request.Price is not decimal price || price < 0) throw new BillingException(400, "price is required and cannot be negative.");

        Product plan;
        try
        {
            plan = (await Call(t => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404 && ex is not OutcomeUnknownException)
        {
            throw new BillingException(404, $"Plan {planId} was not found.");
        }
        var brandIds = (await _brands.ListAsync(ct)).Select(b => b.Id).ToHashSet();
        var brandId = BrandIdOf(plan.ProductFamily?.Handle);
        if (plan.ArchivedAt != null || brandId == null || !brandIds.Contains(brandId.Value))
            throw new BillingException(404, $"Plan {planId} was not found.");
        if (plan.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(422, "The plan has no default price point.");

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's own currency; the plan's monthly price already applies.");
        if (site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(422, $"{currency} is not a currency enabled on the billing site.");

        var claim = $"ccy:{planId}:{currency}";
        await _claims.ClaimAsync(claim, ct);
        try
        {
            CurrencyPrice? Find(IReadOnlyList<CurrencyPrice> l) =>
                l.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);

            Task UpdateAsync(int priceId) =>
                Call<MaxioAdvancedBilling.Models.CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId, Price = (double)price }]
                        }
                    }, cancellationToken: t), ct,
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null);

            var existing = Find(await ReadCurrencyPricesAsync(planId, pricePointId, ct));
            try
            {
                if (existing?.Id is int priceId)
                {
                    await UpdateAsync(priceId);
                }
                else
                {
                    await Call<MaxioAdvancedBilling.Models.CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        t => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }]
                            }
                        }, cancellationToken: t), ct,
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null);
                    if (price != decimal.Round(price) && Find(await ReadCurrencyPricesAsync(planId, pricePointId, ct))?.Id is int newId)
                        await UpdateAsync(newId); // Create takes whole units only; set the exact amount.
                }
            }
            catch (OutcomeUnknownException) { /* settled by the read-back below */ }

            var after = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
            if (Find(after) == null) throw new OutcomeUnknownException(new InvalidOperationException("currency price not found after write"));
            return new PlanCurrencyPricesResponse(planId, after.Select(p => new CurrencyPriceDto(p.Id, p.Currency, p.Price, p.FormattedPrice, p.Role?.Value)).ToList());
        }
        finally
        {
            await _claims.ReleaseAsync(claim);
        }
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPricesAsync(int planId, int pricePointId, CancellationToken ct)
    {
        var pp = await Call(t => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: t), ct);
        return pp.PricePoint.CurrencyPrices ?? [];
    }

    // ---------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, in the form YYYY-MM-DD.");
        var sub = await ReadAsync(id, ct);
        if (IsEnded(sub.State)) throw new BillingException(409, "A cancelled subscription has no next billing date.");
        var reference = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt
            ?? throw new BillingException(422, "The subscription has no billing date to move.");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(reference.Offset).DateTime);
        if (day <= today) throw new BillingException(422, "The next billing date must be in the future.");

        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(reference.TimeOfDay)), reference.Offset);
        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                t => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t), ct, e => e.TryGetErrorListResponse1(out var b) ? Join(b) : null);
        }
        catch (OutcomeUnknownException) { /* settled by the read-back below */ }

        var after = await ReadAsync(id, ct);
        var next = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (next == null || DateOnly.FromDateTime(next.Value.DateTime) != day)
            throw new BillingException(422, "Maxio did not move the next billing date to the requested day.");
        return await ToDtoAsync(after, ct);
    }

    // ---------------------------------------------------------- Maxio call boundary

    private static string? Join(ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);

    private Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) => Guard(call, ct);

    private Task<T> Call<T, TErr>(Func<CancellationToken, Task<T>> call, CancellationToken ct, Func<TErr, string?> reason)
        where TErr : ApiError =>
        Guard(async t =>
        {
            try
            {
                return await call(t);
            }
            catch (ApiException<TErr> ex)
            {
                throw Refusal((int)ex.StatusCode, reason(ex.Error), ex);
            }
        }, ct);

    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<RawError> ex)
        {
            throw Refusal((int)ex.StatusCode, ex.Error.ReadAsString(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Refusal((int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio connection failure");
            throw new OutcomeUnknownException(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "Billing provider unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OutcomeUnknownException(new TimeoutException("Maxio call budget exceeded"));
        }
    }

    private BillingException Refusal(int status, string? detail, Exception inner)
    {
        _logger.LogWarning("Maxio answered HTTP {Status}: {Detail}", status, detail);
        var message = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : detail.Trim();
        return status switch
        {
            401 or 403 => new BillingException(502, "Billing provider unavailable.", inner),
            429 => new BillingException(503, "Billing provider is busy; try again later.", inner),
            404 => new BillingException(404, message, inner),
            >= 400 and < 500 => new BillingException(status == 400 ? 422 : status, message, inner),
            _ => new BillingException(502, "Billing provider failed.", inner),
        };
    }
}
