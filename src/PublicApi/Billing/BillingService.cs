using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All subscription billing behaviour. Maxio is the system of record; this class only translates
/// shopper/staff requests into Maxio calls and Maxio failures into 4xx/5xx reasons.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly WriteClaims _claims;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, MaxioSettings settings, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _settings = settings;
        _catalog = catalog;
        _users = users;
        _claims = new WriteClaims(catalog);
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanListView> ListPlansAsync(CancellationToken ct) => Bounded(async t =>
    {
        var (products, truncated) = await OfferedProductsAsync(t);
        var brands = await BrandsByProductAsync(t);
        return new PlanListView(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }, ct);

    private async Task<(List<Product> Products, bool Truncated)> OfferedProductsAsync(CancellationToken ct)
    {
        const int maxPages = 25;
        var result = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > maxPages)
            {
                truncated = true;
                break;
            }
            var batch = await Raw(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null)
                    continue;
                if (!string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle)
                    && !string.Equals(p.ProductFamily?.Handle, _settings.ProductFamilyHandle.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(p);
            }
            if (batch.Count < PageSize)
                break;
        }
        return (result, truncated);
    }

    private async Task<Dictionary<int, string>> BrandsByProductAsync(CancellationToken ct)
    {
        return await (from pb in _catalog.PlanBrands
                      join b in _catalog.CatalogBrands on pb.CatalogBrandId equals b.Id
                      select new { pb.ProductId, b.Brand }).ToDictionaryAsync(x => x.ProductId, x => x.Brand, ct);
    }

    private static PlanView ToPlan(Product p, IReadOnlyDictionary<int, string> brands)
    {
        var id = p.Id ?? 0;
        brands.TryGetValue(id, out var brand);
        var interval = p.Interval is null ? "" : $"{p.Interval} {p.IntervalUnit?.Value}";
        return new PlanView(id, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, interval, brand);
    }

    private async Task<Product> RequireOfferedPlanAsync(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var (products, _) = await OfferedProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is null)
            throw new BillingException(404, $"Plan '{planHandle.Trim()}' is not a plan that can be subscribed to.");
        return plan;
    }

    // -------------------------------------------------------- shopper identity

    private static string ReferenceFor(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new BillingException(401, "The caller's identity is missing from the token.");
        return userName.Trim().ToLowerInvariant();
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);

        async Task<int?> Find()
        {
            try
            {
                var c = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
                return c.Customer.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                throw Translate(ex);
            }
        }

        var existing = await Find();
        if (existing is not null)
            return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            email = userName.Contains('@') ? userName : $"{reference}@example.com";
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var first = string.IsNullOrWhiteSpace(local) ? reference : local;

        return await _claims.RunAsync($"customer:{reference}", async () =>
        {
            try
            {
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = first, LastName = userName.Trim(), Email = email, Reference = reference
                        }
                    }
                }, cancellationToken: ct);
                return created.Customer.Id ?? throw new BillingException(502, "Billing system returned a customer without an id.");
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                // the customer may already exist (another instance, an earlier attempt): re-read by reference
                var again = await Find();
                if (again is not null)
                    return again.Value;
                throw Translate(ex, ex.Error.TryGetRawError(out var r) ? r.ReadAsString() : "Billing system rejected the customer.");
            }
            catch (Exception ex) when (ex is SdkConnectionException)
            {
                var again = await Find();
                if (again is not null)
                    return again.Value;
                throw Translate(ex);
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                throw Translate(ex);
            }
        }, ct);
    }

    private async Task<Subscription> OwnedSubscriptionAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        var reference = ReferenceFor(userName);
        var sub = await ReadSubscriptionAsync(subscriptionId, ct);
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// What the subscription looked like when the request arrived. Identical concurrent requests see the same
    /// version and share one write; once the subscription has changed, the same request is a new intent.
    /// </summary>
    private static string Version(Subscription s) => $"{StateOf(s)}:{s.Product?.Handle}:{s.UpdatedAt?.UtcTicks}";

    private static string StateOf(Subscription s) => s.State?.Value ?? "";

    private static SubscriptionView ToView(Subscription s)
    {
        // paid: the shopper owes nothing. An unknown balance is not "owes nothing".
        var balance = s.BalanceInCents;
        return new SubscriptionView(s.Id ?? 0, StateOf(s), s.Product?.Handle, s.Product?.Name,
            balance is not null && balance <= 0, balance is > 0 ? balance.Value / 100m : 0m, s.CurrentPeriodEndsAt);
    }

    // ------------------------------------------------------------ subscriptions

    public Task<SubscriptionView> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var reference = ReferenceFor(userName);
        var plan = await RequireOfferedPlanAsync(planHandle, t);
        var customerId = await EnsureCustomerAsync(userName!, t);
        var site = await ReadSiteAsync(t);
        var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        return await _claims.RunAsync($"subscribe:{reference}:{plan.Handle}", async () =>
        {
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection
                        }
                    }
                }, cancellationToken: t);
                return ToView(created.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
            }
            catch (SdkConnectionException ex)
            {
                // outcome unknown: the subscription may exist. Settle it by re-reading the customer's subscriptions.
                var found = await FindRecentSubscriptionAsync(customerId, plan.Handle!, startedAt, t);
                if (found is not null)
                    return ToView(found);
                throw Translate(ex);
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                throw Translate(ex);
            }
        }, t);
    }, ct);

    private async Task<Subscription?> FindRecentSubscriptionAsync(int customerId, string planHandle, DateTimeOffset since, CancellationToken ct)
    {
        try
        {
            var list = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return list.Select(x => x.Subscription)
                .Where(s => s is not null && s.Product?.Handle == planHandle && s.CreatedAt >= since)
                .OrderByDescending(s => s!.CreatedAt).FirstOrDefault();
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            return null;
        }
    }

    public Task<SubscriptionView> GetSubscriptionAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(async t =>
        ToView(await OwnedSubscriptionAsync(userName, subscriptionId, t)), ct);

    public Task<SubscriptionView> PauseAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        var state = StateOf(sub);
        if (state != "active" && state != "trialing")
            throw new BillingException(409, $"Only an active or trialing subscription can be paused (this one is {state}).");
        return await _claims.RunAsync($"pause:{subscriptionId}:{Version(sub)}", async () =>
        {
            try
            {
                await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
            }
            catch (ApiException<PauseSubscriptionError> ex)
            {
                throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                return await SettleAsync(subscriptionId, s => StateOf(s) == "on_hold", ex, t);
            }
            return await ReloadAsync(subscriptionId, t);
        }, t);
    }, ct);

    public Task<SubscriptionView> ResumeAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        if (StateOf(sub) != "on_hold")
            throw new BillingException(409, $"Only a paused subscription can be resumed (this one is {StateOf(sub)}).");
        return await _claims.RunAsync($"resume:{subscriptionId}:{Version(sub)}", async () =>
        {
            try
            {
                await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t);
            }
            catch (ApiException<ResumeSubscriptionError> ex)
            {
                throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                return await SettleAsync(subscriptionId, s => StateOf(s) != "on_hold", ex, t);
            }
            return await ReloadAsync(subscriptionId, t);
        }, t);
    }, ct);

    public Task<SubscriptionView> CancelAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        if (StateOf(sub) == "canceled")
            throw new BillingException(409, "The subscription is already canceled.");
        return await _claims.RunAsync($"cancel:{subscriptionId}:{Version(sub)}", async () =>
        {
            try
            {
                await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: t);
            }
            catch (ApiException<CancelSubscriptionError> ex)
            {
                throw Translate(ex, ex.Error.TryGetRawError(out var r) ? r.ReadAsString() : "Billing system refused the cancellation.");
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                return await SettleAsync(subscriptionId, s => StateOf(s) == "canceled", ex, t);
            }
            return await ReloadAsync(subscriptionId, t);
        }, t);
    }, ct);

    public Task<SubscriptionView> RestartAsync(string? userName, int subscriptionId, CancellationToken ct) => Bounded(async t =>
    {
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        if (StateOf(sub) != "canceled")
            throw new BillingException(409, $"Only a canceled subscription can be restarted (this one is {StateOf(sub)}).");
        return await _claims.RunAsync($"restart:{subscriptionId}:{Version(sub)}", async () =>
        {
            await ReactivateAsync(subscriptionId, t);
            return await ReloadAsync(subscriptionId, t);
        }, t);
    }, ct);

    private async Task ReactivateAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            // preserve_balance: money owed at cancellation must not be silently cleared
            await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: ct);
        }
        catch (ApiException<ReactivateSubscriptionError> ex)
        {
            throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            // PUT may have landed: settle by re-reading
            var s = await ReadSubscriptionAsync(subscriptionId, ct);
            if (s is not null && StateOf(s) != "canceled")
                return;
            throw Translate(ex);
        }
    }

    public Task<SubscriptionView> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOfferedPlanAsync(planHandle, t);
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        var state = StateOf(sub);
        var sameAsCurrent = sub.Product?.Handle == plan.Handle;

        if (state == "canceled")
        {
            return await _claims.RunAsync($"switch:{subscriptionId}:{plan.Handle}:{Version(sub)}", async () =>
            {
                // a canceled subscription cannot be migrated: move it to the plan, then reactivate it onto that plan
                if (!sameAsCurrent)
                {
                    try
                    {
                        await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: t);
                    }
                    catch (ApiException<UpdateSubscriptionError> ex)
                    {
                        throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
                    }
                    catch (Exception ex) when (ex is SdkException or ApiException)
                    {
                        var s = await ReadSubscriptionAsync(subscriptionId, t);
                        if (s?.Product?.Handle != plan.Handle)
                            throw Translate(ex);
                    }
                }
                await ReactivateAsync(subscriptionId, t);
                var final = await ReadSubscriptionAsync(subscriptionId, t)
                            ?? throw new BillingException(502, "Subscription could not be re-read after switching.");
                if (final.Product?.Handle != plan.Handle || StateOf(final) == "canceled")
                    throw new BillingException(502, "The billing system did not put the subscription on the new plan.");
                return ToView(final);
            }, t);
        }

        if (state != "active" && state != "trialing")
            throw new BillingException(409, $"A subscription that is {state} cannot be switched to another plan.");
        if (sameAsCurrent)
            throw new BillingException(409, "The subscription is already on that plan.");

        return await _claims.RunAsync($"switch:{subscriptionId}:{plan.Handle}:{Version(sub)}", async () =>
        {
            try
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, cancellationToken: t);
            }
            catch (ApiException<MigrateSubscriptionProductError> ex)
            {
                throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                return await SettleAsync(subscriptionId, s => s.Product?.Handle == plan.Handle, ex, t);
            }
            return await ReloadAsync(subscriptionId, t);
        }, t);
    }, ct);

    private async Task<SubscriptionView> ReloadAsync(int subscriptionId, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(subscriptionId, ct)
                ?? throw new BillingException(502, "Subscription could not be re-read.");
        return ToView(s);
    }

    /// <summary>A write failed in a way that may still have landed: look at the provider before answering.</summary>
    private async Task<SubscriptionView> SettleAsync(int subscriptionId, Func<Subscription, bool> done, Exception cause, CancellationToken ct)
    {
        if (cause is ApiException and not ResponseDeserializationException)
            throw Translate(cause);
        try
        {
            var s = await ReadSubscriptionAsync(subscriptionId, ct);
            if (s is not null && done(s))
                return ToView(s);
        }
        catch (BillingException)
        {
        }
        throw Translate(cause);
    }

    // -------------------------------------------------------------------- usage

    public Task<UsageView> UsageAsync(string? userName, int subscriptionId, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted yyyy-MM-dd.");
        var sub = await OwnedSubscriptionAsync(userName, subscriptionId, t);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;

        var truncated = false;
        // this operation takes no paging arguments: one call returns every component
        var listed = await Raw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t));
        var components = listed.Select(b => b.Component).Where(c => c is not null).Select(c => c!).ToList();

        var result = new List<UsageComponentView>();
        foreach (var comp in components)
        {
            var kind = comp.Kind?.Value;
            if ((kind != "metered_component" && kind != "prepaid_usage_component") || comp.ComponentId is null)
                continue;
            var entries = new List<UsageEntryView>();
            var compTruncated = false;
            for (var page = 1; ; page++)
            {
                if (page > 50) { compTruncated = true; break; }
                var batch = await Raw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdModel.Int(comp.ComponentId.Value),
                    // widened by a day each side; the exact calendar day is applied below in the site's offset
                    SinceDate = new DateTimeOffset(day.AddDays(-1), offset),
                    UntilDate = new DateTimeOffset(day.AddDays(2), offset),
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is null || u.Id is null) continue;
                    if (u.CreatedAt.Value.ToOffset(offset).Date != day.Date) continue;
                    entries.Add(new UsageEntryView(u.Id.Value, u.CreatedAt.Value, QuantityText(u.Quantity), u.Memo));
                }
                if (batch.Count < PageSize) break;
            }
            result.Add(new UsageComponentView(comp.ComponentId.Value, comp.Name, comp.UnitName, entries, compTruncated));
        }

        return new UsageView(subscriptionId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result,
            truncated || result.Any(r => r.Truncated));
    }, ct);

    private static string QuantityText(Quantity1? q)
    {
        if (q is null) return "0";
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "0";
    }

    // --------------------------------------------------------------- staff: plans

    public Task<PlanView> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand))
            throw new BillingException(400, "brand is required.");
        var brandName = brand.Trim();
        var catalogBrand = await _catalog.CatalogBrands
            .FirstOrDefaultAsync(b => b.Brand.ToLower() == brandName.ToLower(), t);
        if (catalogBrand is null)
            throw new BillingException(400, $"Brand '{brandName}' is not a brand in the shop's catalog.");

        var handle = Slug(name);
        if (handle.Length == 0)
            throw new BillingException(400, "name must contain letters or digits.");
        var familyId = await ResolveFamilyAsync(t);

        return await _claims.RunAsync($"plan:{handle}", async () =>
        {
            Product? product = null;
            try
            {
                var created = await _client.Products.CreateProduct(new CreateProductRequest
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
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: t);
                product = created.Product;
            }
            catch (Exception ex) when (ex is ApiException<CreateProductError> or SdkConnectionException)
            {
                // refused because it exists already, or outcome unknown: re-read by the handle we sent
                product = await ReadProductByHandleAsync(handle, t);
                if (product is null)
                {
                    if (ex is ApiException<CreateProductError> pe)
                        throw Translate(pe, ErrorText(pe.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, pe.Error));
                    throw Translate(ex);
                }
                var existingBrand = await _catalog.PlanBrands.FirstOrDefaultAsync(p => p.ProductId == product.Id, t);
                if (existingBrand is null || existingBrand.CatalogBrandId != catalogBrand.Id
                    || product.PriceInCents != (long)(monthlyPrice.Value * 100m))
                    throw new BillingException(409, $"A plan with the handle '{handle}' already exists.");
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                throw Translate(ex);
            }

            var productId = product?.Id ?? throw new BillingException(502, "Billing system returned a plan without an id.");
            if (!await _catalog.PlanBrands.AnyAsync(p => p.ProductId == productId, t))
            {
                _catalog.PlanBrands.Add(new PlanBrand { ProductId = productId, CatalogBrandId = catalogBrand.Id });
                await _catalog.SaveChangesAsync(t);
            }
            return new PlanView(productId, product.Handle ?? handle, product.Name ?? name.Trim(), product.Description,
                (product.PriceInCents ?? 0) / 100m, "1 month", catalogBrand.Brand);
        }, t);
    }, ct);

    private async Task<Product?> ReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int> ResolveFamilyAsync(CancellationToken ct)
    {
        var families = (await Raw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
            .Select(f => f.ProductFamily).Where(f => f is not null && f.ArchivedAt is null && f.Id is not null).ToList();
        if (!string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            var match = families.FirstOrDefault(f => string.Equals(f!.Handle, _settings.ProductFamilyHandle.Trim(), StringComparison.OrdinalIgnoreCase));
            return match?.Id ?? throw new BillingException(409, "The configured product family does not exist in the billing system.");
        }
        if (families.Count == 0)
            throw new BillingException(409, "The billing system has no product family to add plans to.");
        // several families and none configured: plans go into the oldest one (lowest id), deterministically
        return families.OrderBy(f => f!.Id).First()!.Id!.Value;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public Task<CurrencyPriceView> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO currency code.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "price must be a positive amount with at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        Product? product;
        try
        {
            product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Plan not found.");
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            throw Translate(ex);
        }
        if (product is null || product.ArchivedAt is not null)
            throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

        var site = await ReadSiteAsync(t);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the site's primary currency; the plan's own price is in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is not enabled as a currency on the billing site.");

        return await _claims.RunAsync($"currency:{planId}:{code}:{price.Value.ToString(CultureInfo.InvariantCulture)}", async () =>
        {
            var pp = (await Raw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: t))).PricePoint;
            if (pp.Type == PricePointType.Custom)
                throw new BillingException(409, "Currency prices cannot be set on a custom price point.");
            if (pp.TrialPriceInCents is > 0 || pp.InitialChargeInCents is > 0)
                throw new BillingException(409, "Plans with a trial or initial charge cannot be priced in another currency here.");

            var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (existing?.Id is int existingId)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }]
                        }
                    }, cancellationToken: t);
                }
                else
                {
                    if (decimal.Truncate(price.Value) != price.Value)
                        throw new BillingException(400, "A new currency price must be a whole amount of the currency.");
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: t);
                }
            }
            catch (ApiException<CreateProductCurrencyPricesError> ex)
            {
                throw Translate(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors is not null
                    ? string.Join("; ", b.Errors.Select(e => $"{e.Key}: {e.Value}")) : RawText(ex.Error));
            }
            catch (ApiException<UpdateProductCurrencyPricesError> ex)
            {
                throw Translate(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors is not null
                    ? string.Join("; ", b.Errors.Select(e => $"{e.Key}: {e.Value}")) : RawText(ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                // outcome may be unknown: re-read the price point
                var again = (await Raw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: t))).PricePoint;
                var cp = again.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (cp?.Price is null || (decimal)cp.Price.Value != price.Value)
                    throw Translate(ex);
            }
            return new CurrencyPriceView(planId, code, price.Value);
        }, t);
    }, ct);

    // ------------------------------------------------- staff: next billing date

    public Task<NextBillingView> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted yyyy-MM-dd.");
        var sub = await ReadSubscriptionAsync(subscriptionId, t) ?? throw new BillingException(404, "Subscription not found.");
        var state = StateOf(sub);
        if (state is "canceled" or "on_hold" or "expired" or "pending" or "failed_to_create" or "paused")
            throw new BillingException(409, $"A {state} subscription has no next billing date to set.");

        // keep the time of day and offset Maxio already bills at: a bare date would mean noon in the site's time zone
        var anchor = sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt
                     ?? throw new BillingException(409, "The subscription has no billing schedule to move.");
        var target = new DateTimeOffset(day.Date.Add(anchor.TimeOfDay), anchor.Offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(400, "date must be in the future.");

        return await _claims.RunAsync($"nextbilling:{subscriptionId}:{day:yyyy-MM-dd}:{Version(sub)}", async () =>
        {
            try
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t);
            }
            catch (ApiException<UpdateSubscriptionError> ex)
            {
                throw Translate(ex, ErrorText(ex.Error.TryGetErrorListResponse1(out var b) ? b.Errors : null, ex.Error));
            }
            catch (Exception ex) when (ex is SdkException or ApiException)
            {
                var s = await ReadSubscriptionAsync(subscriptionId, t);
                if (s?.CurrentPeriodEndsAt is null || s.CurrentPeriodEndsAt.Value.ToOffset(anchor.Offset).Date != day.Date)
                    throw Translate(ex);
            }
            var confirmed = await ReadSubscriptionAsync(subscriptionId, t)
                            ?? throw new BillingException(502, "Subscription could not be re-read.");
            var ends = confirmed.CurrentPeriodEndsAt;
            if (ends is null || ends.Value.ToOffset(anchor.Offset).Date != day.Date)
                throw new BillingException(502, "The billing system did not move the next billing date.");
            return new NextBillingView(subscriptionId, ends.Value, StateOf(confirmed));
        }, t);
    }, ct);

    // ------------------------------------------------------------------ helpers

    private async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await Raw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;

    /// <summary>One total budget for the whole request, shared by every Maxio call it makes.</summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>Runs a call whose failures are raw (no typed body) and maps them to a BillingException.</summary>
    private async Task<T> Raw<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkException or ApiException)
        {
            throw Translate(ex);
        }
    }

    private static string ErrorText(IReadOnlyList<string>? errors, ApiError error)
    {
        if (errors is { Count: > 0 })
            return string.Join("; ", errors);
        return RawText(error);
    }

    private static string RawText(ApiError error) =>
        error.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : "The billing system rejected the request.";

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private BillingException Translate(Exception ex, string? reason = null)
    {
        switch (ex)
        {
            case BillingException be:
                return be;
            case ApiException api:
                var status = (int)api.StatusCode;
                if (ex is ApiException<RawError> raw && string.IsNullOrWhiteSpace(reason))
                    reason = Trim(raw.Error.ReadAsString());
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri?.AbsolutePath);
                if (ex is ResponseDeserializationException)
                    return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
                return status switch
                {
                    404 => new BillingException(404, "Not found in the billing system.", ex),
                    409 or 422 or 400 => new BillingException(status == 400 ? 422 : status,
                        string.IsNullOrWhiteSpace(reason) ? "The billing system rejected the request." : reason, ex),
                    401 or 403 => new BillingException(502, "The billing system is not available.", ex),
                    429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
                    _ => new BillingException(502, "The billing system failed to process the request.", ex)
                };
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are not usable");
                return new BillingException(502, "The billing system is not available.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new BillingException(502, "The billing system is unreachable.", ex);
        }
    }
}
