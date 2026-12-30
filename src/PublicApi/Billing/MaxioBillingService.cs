using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Nothing is stored locally: every answer is read
/// from, or confirmed by, Maxio.
/// </summary>
public class MaxioBillingService
{
    public const string ReferencePrefix = "eshop:";
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int MaxPages = 50;
    private const int PageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<List<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        var products = await ListOfferedProductsAsync(ct);
        return products.Select(ToPlan).ToList();
    }

    private async Task<List<Product>> ListOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "The plan list is too long to read completely.");
            var current = await MaxioCalls.CallRaw(
                c => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: c),
                _logger, "ListProducts", ct);
            foreach (var item in current)
                if (item.Product is { } p && p.ArchivedAt is null)
                    all.Add(p);
            if (current.Count < PageSize) break;
        }
        return all;
    }

    private static PlanDto ToPlan(Product p)
    {
        var cents = p.PriceInCents ?? 0;
        var plan = new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle,
            Name = p.Name,
            Description = p.Description,
            PriceInCents = cents,
            Price = cents / 100m,
            Interval = $"{p.Interval ?? 1} {p.IntervalUnit?.Value ?? "month"}",
        };
        var family = p.ProductFamily;
        if (family?.Handle is { } fh && fh.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandFamilyPrefix.Length..], out var brandId))
        {
            plan.BrandId = brandId;
            plan.Brand = family.Name;
        }
        else
        {
            plan.Brand = family?.Name;
        }
        return plan;
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("A plan handle is required.");
        var offered = await ListOfferedProductsAsync(ct);
        var match = offered.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return match ?? throw BillingException.Unprocessable($"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- identity / customer

    public static string ReferenceFor(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return ReferencePrefix + name.Trim().ToLowerInvariant();
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await MaxioCalls.CallRaw(
                c => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: c),
                _logger, "ReadCustomerByReference", ct);
            return response.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var reference = ReferenceFor(user);
        return await _converge.Once("customer:" + reference,
            c => FindCustomerAsync(reference, c),
            async c =>
            {
                var (first, last, email) = await DescribeAsync(user.Identity!.Name!.Trim());
                var created = await MaxioCalls.Call<CustomerResponse, CreateCustomerError>(
                    cc => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = reference }
                        }
                    }, cancellationToken: cc),
                    e => e.TryGetCustomerErrorResponseModel(out var b) ? b : null,
                    _logger, "CreateCustomer", c);
                return created.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
            }, ct);
    }

    private async Task<(string First, string Last, string Email)> DescribeAsync(string userName)
    {
        string? email = userName.Contains('@') ? userName : null;
        if (email is null)
        {
            var appUser = await _users.FindByNameAsync(userName);
            email = appUser?.Email;
        }
        email ??= Sanitize(userName) + "@users.eshoponweb.invalid";
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper", email);
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return sb.Length == 0 ? "shopper" : sb.ToString();
    }

    // ---------------------------------------------------------------- subscriptions

    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create" };

    private static bool IsLive(Subscription s) => s.State is { } st && !EndedStates.Contains(st.Value);

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var handle = plan.Handle!;
        var customer = await EnsureCustomerAsync(user, ct);
        var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without an id.");

        var site = await MaxioCalls.CallRaw(c => _client.Sites.ReadSite(cancellationToken: c), _logger, "ReadSite", ct);
        var relationship = site.Site.RelationshipInvoicingEnabled == true;

        var subscription = await _converge.Once($"subscribe:{customerId}:{handle}",
            c => FindLiveSubscriptionAsync(customerId, handle, c),
            async c =>
            {
                var created = await MaxioCalls.Call<MaxioSubscriptionResponse, CreateSubscriptionError>(
                    cc => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = relationship ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                            }
                        }
                    }, cancellationToken: cc),
                    e => e.TryGetErrorListResponseModel(out var b) ? b : null,
                    _logger, "CreateSubscription", c);
                return created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            }, ct);
        return await ToDtoAsync(subscription, ct);
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string handle, CancellationToken ct)
    {
        var list = await MaxioCalls.CallRaw(
            c => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c),
            _logger, "ListCustomerSubscriptions", ct);
        return list.Select(r => r.Subscription)
            .FirstOrDefault(s => s is not null && s.Product?.Handle == handle && IsLive(s));
    }

    public async Task<Subscription> LoadOwnedAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var reference = ReferenceFor(user);
        Subscription? sub;
        try
        {
            var response = await MaxioCalls.CallRaw(
                c => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c),
                _logger, "ReadSubscription", ct);
            sub = response.Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            sub = null;
        }
        if (sub is null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> GetAsync(ClaimsPrincipal user, int id, CancellationToken ct) =>
        await ToDtoAsync(await LoadOwnedAsync(user, id, ct), ct);

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? throw new BillingException(502, "The billing system returned no balance.");
        var paid = balance <= 0 && await OpenInvoiceDueAsync(s.Id ?? 0, ct) <= 0;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanId = s.Product?.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = balance,
            Paid = paid,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            CancelAtEndOfPeriod = s.CancelAtEndOfPeriod == true,
        };
    }

    private async Task<decimal> OpenInvoiceDueAsync(int subscriptionId, CancellationToken ct)
    {
        decimal due = 0;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "Too many invoices to establish what is owed.");
            var response = await MaxioCalls.CallRaw(
                c => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = subscriptionId,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: c), _logger, "ListInvoices", ct);
            foreach (var inv in response.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
                    due += d;
            if (response.Invoices.Count < PageSize) break;
        }
        return due;
    }

    // pause / resume

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.OnHold) return await ToDtoAsync(sub, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw BillingException.Conflict($"A {sub.State.Value} subscription cannot be paused.");
        var done = await WriteSettlingAsync(user, id, "pause",
            c => MaxioCalls.Call<MaxioSubscriptionResponse, PauseSubscriptionError>(
                cc => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "PauseSubscription", c),
            s => s.State == SubscriptionState.OnHold, ct);
        return await ToDtoAsync(done, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
                return await ToDtoAsync(sub, ct);
            throw BillingException.Conflict($"Only a paused subscription can be resumed (this one is {sub.State?.Value}).");
        }
        var done = await WriteSettlingAsync(user, id, "resume",
            c => MaxioCalls.Call<MaxioSubscriptionResponse, ResumeSubscriptionError>(
                cc => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "ResumeSubscription", c),
            s => s.State != SubscriptionState.OnHold, ct);
        return await ToDtoAsync(done, ct);
    }

    // cancel / restart

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled) return await ToDtoAsync(sub, ct);
        if (sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate)
            throw BillingException.Conflict($"A {sub.State.Value} subscription cannot be canceled.");
        var done = await WriteSettlingAsync(user, id, "cancel",
            c => MaxioCalls.Call<MaxioSubscriptionResponse, CancelSubscriptionError>(
                cc => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: cc),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b : null, _logger, "CancelSubscription", c),
            s => s.State == SubscriptionState.Canceled, ct);
        return await ToDtoAsync(done, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(user, id, ct);
        var state = sub.State;
        if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
        {
            if (sub.CancelAtEndOfPeriod == true || sub.DelayedCancelAt is not null)
            {
                await MaxioCalls.Call<DelayedCancellationResponse, CancelDelayedCancellationError>(
                    c => _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: c),
                    e => e.TryGetNoContent(out var b) ? b.ReadAsString() : null, _logger, "CancelDelayedCancellation", ct);
                return await GetAsync(user, id, ct);
            }
            return await ToDtoAsync(sub, ct);
        }
        if (state != SubscriptionState.Canceled && state != SubscriptionState.Unpaid && state != SubscriptionState.TrialEnded)
            throw BillingException.Conflict($"A {state?.Value} subscription cannot be restarted; subscribe again instead.");

        var done = await WriteSettlingAsync(user, id, "restart",
            c => MaxioCalls.Call<MaxioSubscriptionResponse, ReactivateSubscriptionError>(
                cc => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) },
                }, cancellationToken: cc),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "ReactivateSubscription", c),
            s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded, ct);
        return await ToDtoAsync(done, ct);
    }

    // switch

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var target = plan.Handle!;
        var sub = await LoadOwnedAsync(user, id, ct);
        if (sub.Product?.Handle == target) return await ToDtoAsync(sub, ct);

        var migratable = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        Func<CancellationToken, Task<MaxioSubscriptionResponse>> write = migratable
            ? c => MaxioCalls.Call<MaxioSubscriptionResponse, MigrateSubscriptionProductError>(
                cc => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = true }
                    }
                }, cancellationToken: cc),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "MigrateSubscriptionProduct", c)
            : c => MaxioCalls.Call<MaxioSubscriptionResponse, UpdateSubscriptionError>(
                cc => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                }, cancellationToken: cc),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "UpdateSubscription(product)", c);

        await WriteSettlingAsync(user, id, "switch:" + target, write, s => s.Product?.Handle == target, ct);

        var after = await LoadOwnedAsync(user, id, ct);
        if (after.Product?.Handle != target)
            throw BillingException.Conflict("The billing system did not move the subscription to the new plan.");
        return await ToDtoAsync(after, ct);
    }

    /// <summary>
    /// Performs a state-changing write once: finds first (is it already done?), writes, and if the write is refused or
    /// its outcome is unknown, reads again — what Maxio holds wins over the error.
    /// </summary>
    private Task<Subscription> WriteSettlingAsync(ClaimsPrincipal user, int id, string op,
        Func<CancellationToken, Task<MaxioSubscriptionResponse>> write,
        Func<Subscription, bool> isDone, CancellationToken ct)
    {
        return _converge.Once<Subscription>($"{op}:{id}",
            async c =>
            {
                var current = await LoadOwnedAsync(user, id, c);
                return isDone(current) ? current : null;
            },
            async c =>
            {
                var response = await write(c);
                return await LoadOwnedAsync(user, id, c);
            }, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<DayUsageResponse> UsageAsync(ClaimsPrincipal user, int id, string? date, Guid correlation, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date must be given as YYYY-MM-DD.");
        await LoadOwnedAsync(user, id, ct);

        var components = await MaxioCalls.CallRaw(
            c => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c),
            _logger, "ListSubscriptionComponents", ct);

        var result = new DayUsageResponse(correlation) { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var item in components)
        {
            var comp = item.Component;
            if (comp?.ComponentId is not { } componentId || comp.Kind != ComponentKind.MeteredComponent) continue;

            var entry = new ComponentUsageDto { ComponentId = componentId, Name = comp.Name, UnitName = comp.UnitName };
            // The site's time zone is not exposed: widen the window by a day on each side and keep what falls on the
            // requested calendar day in the offset Maxio itself reports.
            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                    throw new BillingException(502, "Too many usage records to read completely.");
                var pageResult = await MaxioCalls.CallRaw(
                    c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: c), _logger, "ListUsages", ct);
                foreach (var u in pageResult)
                {
                    var usage = u.Usage;
                    if (usage.CreatedAt is not { } at || at.Date != day.Date) continue;
                    var qty = QuantityOf(usage.Quantity);
                    entry.Entries.Add(new UsageEntryDto { At = at, Quantity = qty, Memo = usage.Memo });
                    entry.Quantity += qty;
                }
                if (pageResult.Count < PageSize) break;
            }
            result.Components.Add(entry);
            result.TotalQuantity += entry.Quantity;
        }
        return result;
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<(PlanDto Plan, bool Created)> CreatePlanAsync(string? name, decimal? price, JsonElement brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.BadRequest("name is required.");
        if (price is null) throw BillingException.BadRequest("price is required.");
        if (price <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw BillingException.BadRequest("price must be a positive monthly amount with at most two decimals.");
        var cents = decimal.ToInt64(decimal.Round(price.Value * 100m, 0, MidpointRounding.AwayFromZero));

        var catalogBrand = await ResolveBrandAsync(brand, ct);
        var familyHandle = BrandFamilyPrefix + catalogBrand.Id;
        var productHandle = $"eshop-b{catalogBrand.Id}-{Sanitize(name.Trim())}";

        var created = false;
        var product = await _converge.Once("plan:" + productHandle,
            c => FindProductByHandleAsync(productHandle, c),
            async c =>
            {
                var familyToUse = await EnsureFamilyAsync(familyHandle, catalogBrand.Brand, c);
                var response = await MaxioCalls.Call<ProductResponse, CreateProductError>(
                    cc => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyToUse,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = productHandle,
                                Description = name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                            }
                        }
                    }, cancellationToken: cc),
                    e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "CreateProduct", c);
                created = true;
                return response.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            }, ct);

        if (!created && product.PriceInCents != cents)
            throw BillingException.Conflict($"Plan '{name.Trim()}' already exists for brand '{catalogBrand.Brand}' at a different price.");
        return (ToPlan(product), created);
    }

    private async Task<CatalogBrand> ResolveBrandAsync(JsonElement brand, CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        CatalogBrand? match = null;
        switch (brand.ValueKind)
        {
            case JsonValueKind.Number when brand.TryGetInt32(out var idNum):
                match = all.FirstOrDefault(b => b.Id == idNum);
                break;
            case JsonValueKind.String:
                var text = brand.GetString()?.Trim() ?? "";
                match = int.TryParse(text, out var idText) ? all.FirstOrDefault(b => b.Id == idText) : null;
                match ??= all.FirstOrDefault(b => string.Equals(b.Brand, text, StringComparison.OrdinalIgnoreCase));
                break;
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                throw BillingException.BadRequest("brand is required.");
        }
        return match ?? throw BillingException.Unprocessable("brand is not one of the brands in the catalog.");
    }

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            var r = await MaxioCalls.CallRaw(
                c => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c),
                _logger, "ReadProductByHandle", ct);
            return r.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>The brand's family: ours by handle, else an existing family named like the brand, else a new one.</summary>
    private async Task<string> EnsureFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        if (await FindFamilyAsync(handle, brandName, ct) is { } found) return found;
        try
        {
            await MaxioCalls.Call<ProductFamilyResponse, CreateProductFamilyError>(
                c => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle }
                    }
                }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "CreateProductFamily", ct);
            return handle;
        }
        catch (BillingException)
        {
            return await FindFamilyAsync(handle, brandName, ct) ?? throw new BillingException(502, "The brand could not be set up in the billing system.");
        }
    }

    private async Task<string?> FindFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        var families = await MaxioCalls.CallRaw(
            c => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c),
            _logger, "ListProductFamilies", ct);
        var live = families.Select(f => f.ProductFamily).Where(f => f is { Handle: not null } && f.ArchivedAt is null).ToList();
        return live.FirstOrDefault(f => f!.Handle == handle)?.Handle
            ?? live.FirstOrDefault(f => string.Equals(f!.Name, brandName, StringComparison.OrdinalIgnoreCase))?.Handle;
    }

    // ---------------------------------------------------------------- staff: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw BillingException.BadRequest("currency is required.");
        if (price is null || price <= 0) throw BillingException.BadRequest("price must be a positive amount.");
        var code = currency.Trim().ToUpperInvariant();

        var offered = await ListOfferedProductsAsync(ct);
        var plan = offered.FirstOrDefault(p => p.Id == planId) ?? throw BillingException.NotFound("Plan not found.");
        var pricePointId = plan.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        var site = await MaxioCalls.CallRaw(c => _client.Sites.ReadSite(cancellationToken: c), _logger, "ReadSite", ct);
        var extra = site.Site.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (string.Equals(site.Site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Unprocessable($"{code} is the plan's own currency; its price is the plan price.");
        if (!extra.Any(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase)))
            throw BillingException.Unprocessable($"{code} is not a currency enabled on the billing site.");

        return await _converge.Once($"currency:{planId}:{code}",
            async c =>
            {
                var existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, c);
                return existing is { } e && (decimal?)e.Price == price ? ToCurrencyDto(e) : null;
            },
            async c =>
            {
                var existing = await ReadCurrencyPriceAsync(planId, pricePointId, code, c);
                if (existing is { Id: { } existingId })
                {
                    var updated = await MaxioCalls.Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        cc => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value } }
                            }
                        }, cancellationToken: cc),
                        e => e.TryGetErrorArrayMapResponseModel(out var b) ? b : null, _logger, "UpdateProductCurrencyPrices", c);
                    return ToCurrencyDto(updated.CurrencyPrices.FirstOrDefault(p => p.Id == existingId) ?? existing);
                }
                var created = await MaxioCalls.Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    cc => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = MajorUnits(price.Value),
                                    Role = CurrencyPriceRole.Baseline,
                                }
                            }
                        }
                    }, cancellationToken: cc),
                    e => e.TryGetErrorArrayMapResponseModel(out var b) ? b : null, _logger, "CreateProductCurrencyPrices", c);
                var row = created.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                return ToCurrencyDto(row ?? throw new BillingException(502, "The billing system returned no currency price."));
            }, ct);
    }

    private static int MajorUnits(decimal price)
    {
        if (decimal.Truncate(price) != price)
            throw BillingException.BadRequest("A currency price must be a whole amount of the currency.");
        return decimal.ToInt32(price);
    }

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string code, CancellationToken ct)
    {
        var point = await MaxioCalls.CallRaw(
            c => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: c), _logger, "ReadProductPricePoint", ct);
        return point.PricePoint.CurrencyPrices?.FirstOrDefault(p =>
            string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
    }

    private static CurrencyPriceDto ToCurrencyDto(CurrencyPrice p) =>
        new() { Currency = p.Currency, Price = (decimal)(p.Price ?? 0), FormattedPrice = p.FormattedPrice };

    // ---------------------------------------------------------------- staff: next billing date

    private static readonly string[] BillableStates = { "active", "trialing", "past_due", "soft_failure" };

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)) throw BillingException.BadRequest("date is required.");
        var current = await ReadAnySubscriptionAsync(id, ct);
        if (current.State is not { } st || !BillableStates.Contains(st.Value))
            throw BillingException.Conflict($"A {current.State?.Value} subscription is not billed; its next billing date cannot be set.");

        DateTimeOffset target;
        var offset = current.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        if (DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            target = new DateTimeOffset(d.AddHours(12), offset);
        else if (!DateTimeOffset.TryParse(date.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out target))
            throw BillingException.BadRequest("date must be YYYY-MM-DD or an ISO-8601 instant.");
        if (target <= DateTimeOffset.UtcNow)
            throw BillingException.BadRequest("The next billing date must be in the future.");

        if (!SameDay(current.CurrentPeriodEndsAt, target))
        {
            await MaxioCalls.Call<MaxioSubscriptionResponse, UpdateSubscriptionError>(
                c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var b) ? b : null, _logger, "UpdateSubscription(next_billing_at)", ct);
        }

        var after = await ReadAnySubscriptionAsync(id, ct);
        if (!SameDay(after.CurrentPeriodEndsAt, target))
            throw BillingException.Conflict("The billing system did not apply the new next billing date.");
        return await ToDtoAsync(after, ct);
    }

    private static bool SameDay(DateTimeOffset? actual, DateTimeOffset wanted) =>
        actual is { } a && a.ToOffset(wanted.Offset).Date == wanted.Date;

    private async Task<Subscription> ReadAnySubscriptionAsync(int id, CancellationToken ct)
    {
        var r = await MaxioCalls.CallRaw(
            c => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            _logger, "ReadSubscription", ct);
        return r.Subscription ?? throw BillingException.NotFound("Subscription not found.");
    }
}
