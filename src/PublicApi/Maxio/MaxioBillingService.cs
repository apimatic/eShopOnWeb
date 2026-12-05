using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using SubscriptionModel = MaxioAdvancedBilling.Models.Subscription;
using ProductModel = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Brand, int? BrandId);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, string? PlanName,
    long BalanceInCents, bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);
public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>
/// Everything the billing endpoints do against Maxio. Every refusal leaves as a <see cref="MaxioException"/>.
/// </summary>
public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, CatalogContext db, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _db = db;
        _log = log;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bound(ct);
        var (products, truncated) = await LoadOfferedProductsAsync(cts.Token);
        var brands = await _brands.ListAsync(cts.Token);
        return new PlanListDto(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }

    private async Task<(List<ProductModel> Products, bool Truncated)> LoadOfferedProductsAsync(CancellationToken ct)
    {
        var families = await Run<IReadOnlyList<ProductFamilyResponse>, ApiError>(
            () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct), null);
        var products = new List<ProductModel>();
        var truncated = false;
        foreach (var family in families.Select(f => f.ProductFamily).Where(f => f?.Id != null))
        {
            var familyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture);
            var page = 1;
            while (true)
            {
                if (page > MaxPages) { truncated = true; break; }
                var currentPage = page;
                IReadOnlyList<ProductResponse> batch;
                try
                {
                    batch = await Run<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                        () => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = familyId,
                            Page = currentPage,
                            PerPage = PerPage,
                        }, cancellationToken: ct), null);
                }
                catch (MaxioException e) when (e.StatusCode == 404) { break; }
                if (batch.Count == 0) break;
                products.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))!);
                if (batch.Count < PerPage) break;
                page++;
            }
        }
        return (products, truncated);
    }

    private static PlanDto ToPlan(ProductModel p, IReadOnlyList<CatalogBrand> brands)
    {
        var brand = BrandOfFamily(p.ProductFamily?.Handle, brands);
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, brand?.Brand, brand?.Id);
    }

    private static CatalogBrand? BrandOfFamily(string? familyHandle, IReadOnlyList<CatalogBrand> brands)
    {
        const string prefix = "brand-";
        if (familyHandle != null && familyHandle.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return brands.FirstOrDefault(b => b.Id == id);
        return null;
    }

    private async Task<ProductModel> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioException(400, "planHandle is required.");
        var (products, _) = await LoadOfferedProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new MaxioException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- account link

    private async Task<(ApplicationUser User, string Reference)> ResolveUserAsync(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new MaxioException(401, "The token does not carry a user name.");
        var user = await _users.FindByNameAsync(userName);
        if (user == null)
            throw new MaxioException(401, "The signed-in user no longer exists.");
        return (user, user.UserName!.ToLowerInvariant());
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Run<CustomerResponse, ApiError>(
                () => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), null);
            return r.Customer;
        }
        catch (MaxioException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>Found by reference, created once; a refused create is followed by a lookup by the same reference.</summary>
    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing?.Id != null) return existing;

        var email = user.Email ?? user.UserName!;
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = Capitalize(parts.Length > 0 ? parts[0] : local);
        var last = parts.Length > 1 ? Capitalize(string.Join(' ', parts.Skip(1))) : "Shopper";
        try
        {
            var created = await Settle(
                () => Run<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = reference },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetCustomerErrorResponse1(out var b) ? Describe(b) : null),
                async () => (await FindCustomerAsync(reference, ct)) is { } c ? new CustomerResponse { Customer = c } : null);
            return created.Customer;
        }
        catch (MaxioException e) when (e.StatusCode is 422 or 409)
        {
            var again = await FindCustomerAsync(reference, ct);
            if (again?.Id != null) return again;
            throw;
        }
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var (user, reference) = await ResolveUserAsync(userName);
        var plan = await RequireOfferedPlanAsync(planHandle, token);

        var claimKey = $"subscribe:{reference}:{plan.Handle}";
        await ClaimAsync(claimKey, "A subscription to this plan is already being created.");
        try
        {
            var customer = await EnsureCustomerAsync(user, reference, token);
            var customerId = customer.Id!.Value;

            var current = await ListCustomerSubscriptionsAsync(customerId, token);
            if (current.Any(s => HandleOf(s) == plan.Handle && !IsCanceled(s)))
                throw new MaxioException(409, "You already have a subscription to this plan. Cancel or switch it instead.");

            var site = await Run<SiteResponse, ApiError>(() => _client.Sites.ReadSite(cancellationToken: token), null);
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var created = await Settle(
                () => Run<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
                async () =>
                {
                    var subs = await ListCustomerSubscriptionsAsync(customerId, token);
                    var match = subs.FirstOrDefault(s => HandleOf(s) == plan.Handle && !IsCanceled(s));
                    return match == null ? null : new SubscriptionResponse { Subscription = match };
                });
            return ToDto(created.Subscription);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    private async Task<IReadOnlyList<SubscriptionModel>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var list = await Run<IReadOnlyList<SubscriptionResponse>, ApiError>(
            () => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct), null);
        return list.Select(l => l.Subscription).Where(s => s != null).ToList()!;
    }

    // ---------------------------------------------------------------- read / ownership

    private async Task<SubscriptionModel> LoadOwnedAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        var (_, reference) = await ResolveUserAsync(userName);
        var sub = await ReadAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionModel> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await Run<SubscriptionResponse, ApiError>(
                () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct), null);
            return r.Subscription ?? throw new MaxioException(502, "Maxio returned no subscription.");
        }
        catch (MaxioException e) when (e.StatusCode == 404)
        {
            throw new MaxioException(404, "Subscription not found.");
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        using var cts = Bound(ct);
        return ToDto(await LoadOwnedAsync(userName, subscriptionId, cts.Token));
    }

    // ---------------------------------------------------------------- state changes

    public async Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        var state = StateOf(sub);
        if (state == "on_hold") throw new MaxioException(409, "The subscription is already paused.");
        if (state is "canceled" or "expired" or "pending" or "failed_to_create" or "unpaid")
            throw new MaxioException(409, $"A subscription that is {state} cannot be paused.");
        var after = await Settle(
            () => Run<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
            async () =>
            {
                var s = await ReadAsync(id, token);
                return StateOf(s) == "on_hold" ? new SubscriptionResponse { Subscription = s } : null;
            });
        return ToDto(after.Subscription);
    }

    public async Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (StateOf(sub) != "on_hold")
            throw new MaxioException(409, "Only a paused subscription can be resumed.");
        var after = await Settle(
            () => Run<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
            async () =>
            {
                var s = await ReadAsync(id, token);
                return StateOf(s) != "on_hold" ? new SubscriptionResponse { Subscription = s } : null;
            });
        return ToDto(after.Subscription);
    }

    public async Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        if (IsCanceled(sub)) throw new MaxioException(409, "The subscription is already cancelled.");
        var after = await Settle(
            () => Run<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, token),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b.ToString() : null),
            async () =>
            {
                var s = await ReadAsync(id, token);
                return IsCanceled(s) ? new SubscriptionResponse { Subscription = s } : null;
            });
        return ToDto(after.Subscription);
    }

    public async Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        var state = StateOf(sub);
        if (state is not ("canceled" or "unpaid" or "trial_ended"))
            throw new MaxioException(409, $"Only a cancelled subscription can be restarted; this one is {state}.");
        var after = await Settle(
            () => Run<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // keep what was owed at cancellation: omitting it would clear the balance and flip `paid` without payment
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, NoRetry, token),
                e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
            async () =>
            {
                var s = await ReadAsync(id, token);
                return !IsCanceled(s) ? new SubscriptionResponse { Subscription = s } : null;
            });
        return ToDto(after.Subscription);
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string? userName, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        var plan = await RequireOfferedPlanAsync(planHandle, token);
        if (HandleOf(sub) == plan.Handle)
            throw new MaxioException(409, "The subscription is already on this plan.");

        var claimKey = $"switch:{id}";
        await ClaimAsync(claimKey, "A plan switch for this subscription is already in progress.");
        try
        {
            var state = StateOf(sub);
            Func<Task<SubscriptionResponse>> write = state is "active" or "trialing"
                ? () => Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null)
                : () => Run<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, NoRetry, token),
                    e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null);

            await Settle(write, async () =>
            {
                var s = await ReadAsync(id, token);
                return HandleOf(s) == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
            });

            var after = await ReadAsync(id, token);
            if (HandleOf(after) != plan.Handle)
                throw new MaxioException(409, "Maxio accepted the switch but the subscription is not on the new plan yet (the change is scheduled).");
            return ToDto(after);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> GetUsageAsync(string? userName, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date is required and must look like YYYY-MM-DD.");
        using var cts = Bound(ct);
        var token = cts.Token;
        await LoadOwnedAsync(userName, id, token);

        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>, ApiError>(
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token), null);
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent)
            .GroupBy(c => c!.ComponentId!.Value).Select(g => g.First()).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponentDto>();
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            decimal total = 0;
            var truncated = false;
            var page = 1;
            while (true)
            {
                if (page > MaxPages) { truncated = true; break; }
                var currentPage = page;
                var batch = await Run<IReadOnlyList<UsageResponse>, ApiError>(
                    () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = currentPage,
                        PerPage = PerPage,
                    }, cancellationToken: token), null);
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    // the Maxio filter is date-only and inclusive of the next midnight: keep the requested calendar day only
                    if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                        total += QuantityOf(u);
                }
                if (batch.Count < PerPage) break;
                page++;
            }
            result.Add(new UsageComponentDto(componentId, c.Name, c.UnitName, total, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Any(r => r.Truncated));
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        if (u.Quantity.TryGetInt(out var n)) return n;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new MaxioException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");
        var cents = (long)(monthlyPrice.Value * 100m);

        using var cts = Bound(ct);
        var token = cts.Token;
        var brands = await _brands.ListAsync(token);
        CatalogBrand? chosen = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brand?.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? (int.TryParse(brand, NumberStyles.None, CultureInfo.InvariantCulture, out var asId) ? brands.FirstOrDefault(b => b.Id == asId) : null);
        if (chosen == null)
            throw new MaxioException(400, "brand must be one of the catalog brands: " + string.Join(", ", brands.Select(b => b.Brand)) + ".");

        var handle = Slug(name);
        if (handle.Length == 0) throw new MaxioException(400, "name must contain letters or digits.");

        var claimKey = $"plan:{handle}";
        await ClaimAsync(claimKey, "A plan with this name is already being created.");
        try
        {
            var familyHandle = $"brand-{chosen.Id}";
            await EnsureFamilyAsync(familyHandle, chosen.Brand, token);

            async Task<ProductResponse?> FindProduct()
            {
                try
                {
                    return await Run<ProductResponse, ApiError>(
                        () => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token), null);
                }
                catch (MaxioException e) when (e.StatusCode == 404) { return null; }
            }

            if (await FindProduct() != null)
                throw new MaxioException(409, $"A plan with the handle '{handle}' already exists.");

            var created = await Settle(
                () => Run<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = $"handle:{familyHandle}",
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = $"{name.Trim()} ({chosen.Brand}) monthly plan",
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                            },
                        },
                    }, cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
                FindProduct);
            return ToPlan(created.Product, brands);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    private async Task EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        async Task<ProductFamilyResponse?> Find()
        {
            var list = await Run<IReadOnlyList<ProductFamilyResponse>, ApiError>(
                () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct), null);
            return list.FirstOrDefault(f => f.ProductFamily?.Handle == handle);
        }
        if (await Find() != null) return;
        try
        {
            await Settle(
                () => Run<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
                Find);
        }
        catch (MaxioException e) when (e.StatusCode is 422 or 409)
        {
            if (await Find() == null) throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new MaxioException(400, "currency must be a 3-letter code such as EUR.");
        if (price is null || price <= 0)
            throw new MaxioException(400, "price must be a positive number.");
        var code = currency.Trim().ToUpperInvariant();

        using var cts = Bound(ct);
        var token = cts.Token;
        ProductModel product;
        try
        {
            product = (await Run<ProductResponse, ApiError>(
                () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token), null)).Product;
        }
        catch (MaxioException e) when (e.StatusCode == 404)
        {
            throw new MaxioException(404, $"Plan {planId} does not exist.");
        }
        if (product.ArchivedAt != null) throw new MaxioException(404, $"Plan {planId} is archived.");

        var site = await Run<SiteResponse, ApiError>(() => _client.Sites.ReadSite(cancellationToken: token), null);
        var enabled = site.Site.NonPrimaryCurrencies ?? new List<string>();
        if (!enabled.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new MaxioException(422, $"Currency {code} is not enabled for this site. Enabled additional currencies: {(enabled.Count == 0 ? "none" : string.Join(", ", enabled))}.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new MaxioException(502, "The plan has no default price point.");

        var claimKey = $"currency:{planId}:{code}";
        await ClaimAsync(claimKey, "A price change for this plan and currency is already in progress.");
        try
        {
            async Task<CurrencyPrice?> Existing()
            {
                var pp = await Run<ProductPricePointResponse, ApiError>(
                    () => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: token), null);
                return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            }

            var existing = await Existing();
            if (existing?.Id != null)
            {
                await Settle(
                    () => Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existing.Id.Value, Price = (double)price.Value } },
                            },
                        }, NoRetry, token),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? b.ToString() : null),
                    async () => (await Existing())?.Price == (double)price.Value ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);
            }
            else
            {
                if (price.Value != decimal.Truncate(price.Value))
                    throw new MaxioException(400, "A new currency price must be a whole amount of the currency.");
                await Settle(
                    () => Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, cancellationToken: token),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? b.ToString() : null),
                    async () => (await Existing()) != null ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);
            }

            var stored = await Existing();
            if (stored?.Price == null)
                throw new MaxioException(502, "Maxio did not report the stored currency price.");
            return new CurrencyPriceDto(planId, code, (decimal)stored.Price.Value);
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date is required and must look like YYYY-MM-DD.");
        using var cts = Bound(ct);
        var token = cts.Token;
        var sub = await ReadAsync(id, token);
        var state = StateOf(sub);
        if (state is not ("active" or "trialing" or "past_due" or "soft_failure"))
            throw new MaxioException(409, $"A subscription that is {state} is not billed, so it has no next billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow)
            throw new MaxioException(400, "The next billing date must be in the future.");

        await Settle(
            () => Run<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, NoRetry, token),
                e => e.TryGetErrorListResponse1(out var b) ? Flatten(b) : null),
            async () =>
            {
                var s = await ReadAsync(id, token);
                return OnDay(s, day) ? new SubscriptionResponse { Subscription = s } : null;
            });

        var after = await ReadAsync(id, token);
        if (!OnDay(after, day))
            throw new MaxioException(409, "Maxio accepted the request but the subscription is not scheduled to be billed on that date.");
        return ToDto(after);
    }

    private static bool OnDay(SubscriptionModel s, DateOnly day) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;

    // ---------------------------------------------------------------- helpers

    private static CancellationTokenSource Bound(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task ClaimAsync(string key, string conflictMessage)
    {
        _db.MaxioClaims.Add(new MaxioClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new MaxioException(409, conflictMessage, e);
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.MaxioClaims.FindAsync(key);
            if (row != null)
            {
                _db.MaxioClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not release billing claim {Key}", key);
        }
    }

    /// <summary>Runs a write; when the connection fails after Maxio may have acted, re-reads to settle the outcome.</summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await write();
        }
        catch (MaxioException e) when (e.InnerException is SdkConnectionException)
        {
            T? found = null;
            try { found = await reread(); }
            catch (Exception re) { _log.LogWarning(re, "Re-read after an unknown write outcome failed"); }
            if (found != null) return found;
            throw new MaxioException(504, "Maxio did not answer, so it is unknown whether the change was applied. Check the subscription before trying again.", e);
        }
    }

    private async Task<T> Run<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? describe) where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            string? reason = null;
            try { reason = describe?.Invoke(ex.Error); } catch { /* fall back to the generic reason */ }
            throw Translate((int)ex.StatusCode, reason, ex);
        }
        catch (ApiException<RawError> ex)
        {
            string? reason = null;
            try { reason = Trim(ex.Error.ReadAsString()); } catch { }
            throw Translate((int)ex.StatusCode, reason, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio answered with a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new MaxioException(502, "Maxio returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _log.LogError(ex, "Maxio error HTTP {Status}", (int)ex.StatusCode);
            throw Translate((int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable or timed out");
            throw new MaxioException(504, "Maxio did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or not applied");
            throw new MaxioException(502, "The billing system is not available.", ex);
        }
    }

    private MaxioException Translate(int status, string? reason, Exception inner)
    {
        _log.LogWarning("Maxio refused a request: HTTP {Status} {Reason}", status, reason);
        reason = string.IsNullOrWhiteSpace(reason) ? $"Maxio refused the request (HTTP {status})." : reason;
        return status switch
        {
            401 or 403 => new MaxioException(502, "The billing system is not available.", inner),
            429 => new MaxioException(503, "The billing system is busy; try again shortly.", inner),
            >= 400 and < 500 => new MaxioException(status, reason, inner),
            _ => new MaxioException(502, "The billing system failed to process the request.", inner),
        };
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);

    private static string Flatten(ErrorListResponse1 e) => string.Join("; ", e.Errors ?? new List<string>());
    private static string Describe(object e) => e.ToString() ?? "request refused";

    private static string StateOf(SubscriptionModel s) => s.State?.Value ?? "unknown";
    private static bool IsCanceled(SubscriptionModel s) => StateOf(s) == "canceled";
    private static string? HandleOf(SubscriptionModel s) => s.Product?.Handle;

    private static SubscriptionDto ToDto(SubscriptionModel s)
    {
        if (s.Id == null) throw new MaxioException(502, "Maxio returned a subscription without an id.");
        if (s.BalanceInCents == null) throw new MaxioException(502, "Maxio did not report the balance of the subscription.");
        return new SubscriptionDto(s.Id.Value, StateOf(s), s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value, s.BalanceInCents.Value <= 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9')) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
