using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the shop. Maxio is the system of record: the only local state is the plan brand
/// and the short-lived claims that stop a double submit from reaching Maxio twice.
/// Shopper identity is the Maxio customer reference (= the JWT user name).
/// </summary>
public class MaxioBillingService
{
    public const string PlanFamilyHandle = "eshop-plans";
    private const int PerPage = 200;
    private const int MaxPages = 500;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);
    // Maxio allows only a few concurrent calls per site.
    private static readonly SemaphoreSlim Gateway = new(4);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, IMemoryCache cache, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _cache = cache;
        _log = log;
    }

    // ------------------------------------------------------------------ plans

    public Task<List<PlanDto>> ListPlansAsync(CancellationToken ct) =>
        Bounded(async t => await LoadPlansAsync(t), ct);

    private async Task<List<PlanDto>> LoadPlansAsync(CancellationToken ct)
    {
        var products = await OfferedProductsAsync(ct);
        var brands = await _db.PlanBrands.AsNoTracking().ToListAsync(ct);
        var names = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        return products.Select(p =>
        {
            var dto = ToPlan(p);
            var pb = brands.FirstOrDefault(b => b.Handle == p.Handle);
            if (pb != null)
            {
                dto.BrandId = pb.CatalogBrandId;
                dto.Brand = names.FirstOrDefault(n => n.Id == pb.CatalogBrandId)?.Brand;
            }
            return dto;
        }).ToList();
    }

    private async Task<List<Product>> OfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingUnavailableException("Too many plans to list.");
            var batch = await Call(() => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PerPage, IncludeArchived = false },
                cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (batch.Count < PerPage) return all;
        }
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new RequestValidationException("planHandle is required.");
        var offered = await OfferedProductsAsync(ct);
        return offered.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new NotFoundException($"Plan '{handle}' is not an available plan.");
    }

    // ------------------------------------------------------------------ subscribe

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) =>
        Bounded(async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var site = await GetSiteAsync(t);
            var customerId = await EnsureCustomerAsync(user, t);

            var claimKey = $"sub:{user}:{plan.Handle}";
            await ClaimAsync(claimKey, "A subscription request for this plan is already in progress.", t);
            try
            {
                var started = DateTimeOffset.UtcNow.AddSeconds(-5);
                // No card: invoice (statement sites) / remittance (relationship invoicing sites).
                var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var response = await Call(() => _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, cancellationToken: t),
                    settle: async () =>
                    {
                        // The connection failed: the subscription may exist. Look it up before reporting.
                        var list = await _client.Subscriptions.ListSubscriptions(
                            new Req.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, PerPage = 50, Direction = SortingDirection.Desc },
                            cancellationToken: t);
                        var match = list.Select(s => s.Subscription).FirstOrDefault(s =>
                            s?.Product?.Handle == plan.Handle && s.CreatedAt >= started);
                        return match == null ? null : new SubscriptionResponse { Subscription = match };
                    });
                var sub = response.Subscription ?? throw new BillingUnavailableException("Maxio returned no subscription.");
                return await ToSubscriptionDtoAsync(sub, t);
            }
            finally
            {
                await ReleaseAsync(claimKey);
            }
        }, ct);

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user, ct);
        if (existing != null) return existing.Value;

        var appUser = await _users.FindByNameAsync(user);
        var claimKey = $"cust:{user}";
        try
        {
            await ClaimAsync(claimKey, "Customer creation in progress.", ct);
        }
        catch (ConflictException)
        {
            // Someone else is creating this customer right now: wait for it, then reuse it.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                var again = await FindCustomerAsync(user, ct);
                if (again != null) return again.Value;
            }
            throw;
        }
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = user,
                            LastName = "Shopper",
                            Email = string.IsNullOrWhiteSpace(appUser?.Email) ? $"{user}@example.com" : appUser!.Email!,
                            Reference = user
                        }
                    }
                }, cancellationToken: ct),
                settle: async () =>
                {
                    var found = await FindCustomerRawAsync(user, ct);
                    return found == null ? null : new CustomerResponse { Customer = found };
                });
            return created.Customer.Id ?? throw new BillingUnavailableException("Maxio returned no customer id.");
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    private async Task<int?> FindCustomerAsync(string user, CancellationToken ct) =>
        (await FindCustomerRawAsync(user, ct))?.Id;

    private async Task<Customer?> FindCustomerRawAsync(string user, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            return r.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex, false);
        }
    }

    // ------------------------------------------------------------------ read

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) =>
        Bounded(async t => await ToSubscriptionDtoAsync(await LoadOwnedAsync(user, id, t), t), ct);

    private async Task<Subscription> LoadOwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await LoadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new NotFoundException("Subscription not found.");
        return sub;
    }

    private async Task<Subscription> LoadAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return r.Subscription ?? throw new NotFoundException("Subscription not found.");
        }
        catch (NotFoundException)
        {
            throw new NotFoundException("Subscription not found.");
        }
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var owes = balance > 0;
        if (!owes)
        {
            var site = await GetSiteAsync(ct);
            if (site.RelationshipInvoicingEnabled == true && s.Id.HasValue)
                owes = await HasOpenInvoiceAsync(s.Id.Value, ct);
        }
        return new SubscriptionDto
        {
            Id = s.Id,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PriceInCents = s.Product?.PriceInCents,
            NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false,
            BalanceInCents = balance,
            Paid = !owes
        };
    }

    private async Task<bool> HasOpenInvoiceAsync(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingUnavailableException("Too many invoices to check.");
            var r = await Call(() => _client.Invoices.ListInvoices(
                new Req.Invoices.ListInvoicesRequest { SubscriptionId = subscriptionId, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage },
                cancellationToken: ct));
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return true;
            if (r.Invoices.Count < PerPage) return false;
        }
    }

    // ------------------------------------------------------------------ status

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var current = await LoadOwnedAsync(user, id, t);
            if (current.State == SubscriptionState.OnHold) throw new ConflictException("The subscription is already paused.");
            var r = await Call(() => _client.SubscriptionStatus.PauseSubscription(
                new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                conflict: true, settle: () => SettleStateAsync(id, SubscriptionState.OnHold, t));
            return await ToSubscriptionDtoAsync(r.Subscription!, t);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var current = await LoadOwnedAsync(user, id, t);
            if (current.State != SubscriptionState.OnHold) throw new ConflictException($"Only a paused subscription can be resumed (it is {current.State?.Value}).");
            var r = await Call(() => _client.SubscriptionStatus.ResumeSubscription(
                new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                conflict: true, settle: () => SettleStateAsync(id, null, t, notState: SubscriptionState.OnHold));
            return await ToSubscriptionDtoAsync(r.Subscription!, t);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var current = await LoadOwnedAsync(user, id, t);
            if (current.State == SubscriptionState.Canceled) throw new ConflictException("The subscription is already canceled.");
            var r = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                conflict: true, settle: () => SettleStateAsync(id, SubscriptionState.Canceled, t));
            return await ToSubscriptionDtoAsync(r.Subscription!, t);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var current = await LoadOwnedAsync(user, id, t);
            if (current.State != SubscriptionState.Canceled)
                throw new ConflictException($"Only a canceled subscription can be restarted (it is {current.State?.Value}).");
            var r = await Call(() => _client.SubscriptionStatus.ReactivateSubscription(
                new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: t),
                conflict: true, settle: () => SettleStateAsync(id, null, t, notState: SubscriptionState.Canceled));
            return await ToSubscriptionDtoAsync(r.Subscription!, t);
        }, ct);

    private async Task<SubscriptionResponse?> SettleStateAsync(int id, SubscriptionState? want, CancellationToken ct, SubscriptionState? notState = null)
    {
        var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        var state = r.Subscription?.State;
        var ok = want != null ? state == want : state != notState;
        return ok ? r : null;
    }

    // ------------------------------------------------------------------ switch

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) =>
        Bounded(async t =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, t);
            var current = await LoadOwnedAsync(user, id, t);
            if (current.Product?.Handle == plan.Handle)
                throw new ConflictException("The subscription is already on that plan.");

            if (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing)
            {
                await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: t),
                    conflict: true, settle: () => SettleProductAsync(id, plan.Handle!, t));
            }
            else
            {
                // Migration is refused outside active/trialing: change the product in place (state unchanged).
                await Call(() => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                        }
                    }, cancellationToken: t),
                    conflict: true, settle: () => SettleProductAsync(id, plan.Handle!, t));
            }

            var after = await LoadOwnedAsync(user, id, t);
            if (after.Product?.Handle != plan.Handle)
                throw new ConflictException("Maxio did not move the subscription to the requested plan.");
            return await ToSubscriptionDtoAsync(after, t);
        }, ct);

    private async Task<SubscriptionResponse?> SettleProductAsync(int id, string handle, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription?.Product?.Handle == handle ? r : null;
    }

    // ------------------------------------------------------------------ usage

    public Task<UsageDto> UsageAsync(string user, int id, string? date, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new RequestValidationException("date is required in the form YYYY-MM-DD.");
            var sub = await LoadOwnedAsync(user, id, t);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var from = new DateTimeOffset(day, offset);
            var until = from.AddDays(1);

            var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
            var metered = comps.Select(c => c.Component)
                .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

            var result = new UsageDto { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            foreach (var comp in metered)
            {
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages) throw new BillingUnavailableException("Too many usage records to list.");
                    var batch = await Call(() => _client.SubscriptionComponents.ListUsages(
                        new Req.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = id,
                            ComponentId = comp!.ComponentId!.Value,
                            SinceDate = from,
                            UntilDate = until,
                            Page = page,
                            PerPage = PerPage
                        }, cancellationToken: t));
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        if (u == null) continue;
                        if (u.CreatedAt.HasValue)
                        {
                            var local = u.CreatedAt.Value.ToOffset(offset);
                            if (local < from || local >= until) continue;
                        }
                        var qty = QuantityOf(u.Quantity);
                        result.Usages.Add(new UsageEntryDto
                        {
                            ComponentId = comp!.ComponentId,
                            ComponentHandle = comp.ComponentHandle,
                            ComponentName = comp.Name,
                            Quantity = qty.ToString(CultureInfo.InvariantCulture),
                            Memo = u.Memo,
                            RecordedAt = u.CreatedAt
                        });
                        var key = comp.ComponentHandle ?? comp.ComponentId.ToString()!;
                        result.TotalsByComponent[key] = result.TotalsByComponent.GetValueOrDefault(key) + qty;
                    }
                    if (batch.Count < PerPage) break;
                }
            }
            return result;
        }, ct);

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, string? brandName, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new RequestValidationException("name is required.");
            if (price == null || price < 0) throw new RequestValidationException("price must be zero or more.");
            if (decimal.Round(price.Value, 2) != price.Value) throw new RequestValidationException("price can have at most 2 decimals.");

            var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(t);
            CatalogBrand? brand = brandId != null
                ? brands.FirstOrDefault(b => b.Id == brandId)
                : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brandId == null && string.IsNullOrWhiteSpace(brandName)) throw new RequestValidationException("brand is required.");
            if (brand == null) throw new RequestValidationException("brand must be one of the catalog brands.");

            var handle = Slug(name);
            if (handle.Length == 0) throw new RequestValidationException("name must contain letters or digits.");
            var cents = (long)decimal.Round(price.Value * 100m);

            // Claim the handle (PK) before Maxio is called; carries the brand too.
            var row = new PlanBrand { Handle = handle, CatalogBrandId = brand.Id };
            if (await _db.PlanBrands.AsNoTracking().AnyAsync(p => p.Handle == handle, t))
                throw new DuplicateException($"A plan with handle '{handle}' already exists.");
            _db.PlanBrands.Add(row);
            try { await _db.SaveChangesAsync(t); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(row).State = EntityState.Detached;
                throw new DuplicateException($"A plan with handle '{handle}' already exists.");
            }

            try
            {
                var familyId = await EnsureFamilyAsync(t);
                var created = await Call(() => _client.Products.CreateProduct(
                    new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                Handle = handle,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, cancellationToken: t),
                    settle: async () =>
                    {
                        var list = await OfferedProductsAsync(t);
                        var p = list.FirstOrDefault(x => x.Handle == handle);
                        return p == null ? null : new ProductResponse { Product = p };
                    });
                var product = created.Product;
                row.ProductId = product.Id;
                await _db.SaveChangesAsync(t);
                var dto = ToPlan(product);
                dto.BrandId = brand.Id;
                dto.Brand = brand.Brand;
                return dto;
            }
            catch
            {
                // Maxio refused (or the outcome is not a created plan): free the handle again.
                if (!await ExistsInMaxioSafe(handle, t))
                {
                    _db.PlanBrands.Remove(row);
                    try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { }
                }
                throw;
            }
        }, ct);

    private async Task<bool> ExistsInMaxioSafe(string handle, CancellationToken ct)
    {
        try { return (await OfferedProductsAsync(ct)).Any(p => p.Handle == handle); }
        catch { return true; /* unknown: keep the claim */ }
    }

    private async Task<int> EnsureFamilyAsync(CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == PlanFamilyHandle)?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        try
        {
            var created = await Call(() => _client.ProductFamilies.CreateProductFamily(
                new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = PlanFamilyHandle }
                    }
                }, cancellationToken: ct),
                settle: async () =>
                {
                    var f = await Find();
                    return f == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = f } };
                });
            return created.ProductFamily?.Id ?? throw new BillingUnavailableException("Maxio returned no product family.");
        }
        catch (UnprocessableException)
        {
            // handle taken in the meantime: reuse it
            return await Find() ?? throw new BillingUnavailableException("Could not find or create the plan family.");
        }
    }

    public Task<List<CurrencyPriceDto>> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
                throw new RequestValidationException("currency must be a 3-letter code.");
            if (price == null || price <= 0) throw new RequestValidationException("price must be greater than zero.");
            var cur = currency.Trim().ToUpperInvariant();

            Product product;
            try
            {
                product = (await Call(() => _client.Products.ReadProduct(
                    new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product;
            }
            catch (NotFoundException) { throw new NotFoundException("Plan not found."); }
            if (product.ArchivedAt != null) throw new NotFoundException("Plan not found.");
            var site = await GetSiteAsync(t);
            if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
                throw new UnprocessableException($"{cur} is already the site's primary currency; the plan's price is its price in {cur}.");
            var pricePoint = product.DefaultProductPricePointId
                ?? throw new UnprocessableException("The plan has no default price point.");

            var claimKey = $"ccy:{planId}:{cur}";
            await ClaimAsync(claimKey, $"A {cur} price for this plan was already defined or is being defined.", t, permanent: true);
            try
            {
                var r = await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePoint,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = cur,
                                    Price = (int)price.Value,
                                    Role = CurrencyPriceRole.Baseline
                                }
                            }
                        }
                    }, cancellationToken: t));
                return r.CurrencyPrices.Select(c => new CurrencyPriceDto
                {
                    Currency = c.Currency,
                    Price = c.Price,
                    FormattedPrice = c.FormattedPrice
                }).ToList();
            }
            catch
            {
                await ReleaseAsync(claimKey);   // refused: the currency is not burned
                throw;
            }
        }, ct);

    // ------------------------------------------------------------------ staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) =>
        Bounded(async t =>
        {
            var sub = await LoadAsync(id, t);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;

            DateTimeOffset target;
            if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                target = new DateTimeOffset(day.AddHours(12), offset);   // noon site time: no day drift
            else if (DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
                target = full;
            else
                throw new RequestValidationException("date is required in the form YYYY-MM-DD.");

            if (target.ToOffset(offset).Date <= DateTimeOffset.UtcNow.ToOffset(offset).Date)
                throw new RequestValidationException("The next billing date must be in the future.");
            var billable = new[] { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
                SubscriptionState.Unpaid, SubscriptionState.SoftFailure };
            if (sub.State == null || !billable.Contains(sub.State))
                throw new ConflictException($"A {sub.State?.Value} subscription is not billed, so it has no next billing date to set.");

            await Call(() => _client.Subscriptions.UpdateSubscription(
                new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t),
                conflict: true);

            // The response does not echo the date: re-read and verify.
            var after = await LoadAsync(id, t);
            var actual = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
            if (actual == null || actual.Value.ToOffset(offset).Date != target.ToOffset(offset).Date)
                throw new ConflictException("Maxio did not apply the requested next billing date.");
            return await ToSubscriptionDtoAsync(after, t);
        }, ct);

    // ------------------------------------------------------------------ infrastructure

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio-site", out Site? cached) && cached != null) return cached;
        var s = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        _cache.Set("maxio-site", s, TimeSpan.FromMinutes(5));
        return s;
    }

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingUnavailableException("Billing did not answer in time.");
        }
    }

    /// <summary>Runs one SDK call with the gateway limit and turns every SDK failure into a 4xx/5xx-mapped exception.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, bool conflict = false, Func<Task<T?>>? settle = null) where T : class
    {
        await Gateway.WaitAsync();
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300))
        {
            // A write may have landed: settle by re-reading before reporting.
            if (settle != null)
            {
                try
                {
                    var found = await settle();
                    if (found != null) return found;
                }
                catch (Exception inner) when (inner is not OperationCanceledException)
                {
                    _log.LogWarning(inner, "Could not settle an unknown outcome.");
                }
                throw new BillingUnavailableException("The outcome of the request is unknown; check the subscription before retrying.", ex);
            }
            throw Translate(ex, conflict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not NotFoundException
            && ex is not RequestValidationException && ex is not ConflictException && ex is not UnprocessableException
            && ex is not BillingUnavailableException)
        {
            throw Translate(ex, conflict);
        }
        finally
        {
            Gateway.Release();
        }
    }

    private Exception Translate(Exception ex, bool conflict)
    {
        switch (ex)
        {
            case ApiException<RawError> e: return Map(e.StatusCode, RawText(e.Error), conflict, e);
            case ApiException<CreateSubscriptionError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b1) ? b1 : null, e.Error), conflict, e);
            case ApiException<UpdateSubscriptionError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b2) ? b2 : null, e.Error), conflict, e);
            case ApiException<PauseSubscriptionError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b3) ? b3 : null, e.Error), conflict, e);
            case ApiException<ResumeSubscriptionError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b4) ? b4 : null, e.Error), conflict, e);
            case ApiException<ReactivateSubscriptionError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b5) ? b5 : null, e.Error), conflict, e);
            case ApiException<MigrateSubscriptionProductError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b6) ? b6 : null, e.Error), conflict, e);
            case ApiException<CreateProductError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b7) ? b7 : null, e.Error), conflict, e);
            case ApiException<CreateProductFamilyError> e: return Map(e.StatusCode, Describe(e.Error.TryGetErrorListResponse1(out var b8) ? b8 : null, e.Error), conflict, e);
            case ApiException<CreateCustomerError> e:
                return Map(e.StatusCode, e.Error.TryGetCustomerErrorResponse1(out var ce) ? Json(ce) : RawOf(e.Error), conflict, e);
            case ApiException<CreateProductCurrencyPricesError> e:
                return Map(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var am) ? Json(am) : RawOf(e.Error), conflict, e);
            case ApiException<CancelSubscriptionError> e:
                return Map(e.StatusCode, e.Error.TryGetCancelSubscriptionErrorResponse(out var cs) ? Json(cs) : RawOf(e.Error), conflict, e);
            case ApiException e: // unreadable body (ResponseDeserializationException) or an untyped answer
                return (int)e.StatusCode is >= 200 and < 300
                    ? new BillingUnavailableException("Billing returned a response that could not be processed.", e)
                    : Map(e.StatusCode, "Billing refused the request.", conflict, e);
            case SdkException e:
                _log.LogError(e, "Maxio call failed");
                return new BillingUnavailableException("The billing system is unavailable right now.", e);
            default:
                return ex;
        }
    }

    private Exception Map(HttpStatusCode status, string reason, bool conflict, Exception inner)
    {
        var code = (int)status;
        _log.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
        if (string.IsNullOrWhiteSpace(reason)) reason = "Billing refused the request.";
        return code switch
        {
            404 => new NotFoundException(reason),
            401 or 403 => new BillingUnavailableException("The billing system is not available right now.", inner),
            429 => new BillingUnavailableException("The billing system is busy; try again shortly.", inner),
            422 => conflict ? new ConflictException(reason) : new UnprocessableException(reason),
            >= 500 => new BillingUnavailableException("The billing system is unavailable right now.", inner),
            _ => new RequestValidationException(reason)
        };
    }

    private static string Describe(ErrorListResponse1? list, ApiError error) =>
        list != null && list.Errors.Count > 0 ? string.Join(" ", list.Errors) : RawOf(error);

    private static string RawOf(ApiError error) => error.TryGetRawError(out var raw) ? RawText(raw) : string.Empty;

    private static string RawText(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return text.Length > 500 ? text[..500] : text;
        }
        catch { return string.Empty; }
    }

    /// <summary>Flattens a typed error body into its distinct message strings.</summary>
    private static string Json(object o)
    {
        var strings = new List<string>();
        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.String: strings.Add(e.GetString()!); break;
                case JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Walk(i); break;
                case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
            }
        }
        Walk(JsonSerializer.SerializeToElement(o, o.GetType()));
        return string.Join(" ", strings.Distinct());
    }

    // ------------------------------------------------------------------ claims

    private async Task ClaimAsync(string key, string conflictMessage, CancellationToken ct, bool permanent = false)
    {
        var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing != null && !permanent && DateTime.UtcNow - existing.ClaimedAtUtc > ClaimTtl)
        {
            await ReleaseAsync(key);   // abandoned claim
        }
        var row = new MaxioClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow };
        _db.MaxioClaims.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(row).State = EntityState.Detached;
            throw new ConflictException(conflictMessage);
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (row != null)
            {
                _db.MaxioClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not release claim {Key}", key);
        }
    }

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 100 ? s[..100].Trim('-') : s;
    }
}




