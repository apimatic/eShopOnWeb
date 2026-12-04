using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing, with Maxio as the system of record. Every Maxio refusal reaches
/// the caller as a <see cref="BillingException"/> carrying a 4xx (or 502/503 when it is not the caller's fault).
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan UsageBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        CatalogContext claims, UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => Bounded(Budget, ct, c => OfferedPlansAsync(c));

    private async Task<PlanListResponse> OfferedPlansAsync(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var families = await Maxio(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x?.Id != null && x.ArchivedAt == null))
        {
            var brand = brandNames.FirstOrDefault(b => string.Equals(b, f!.Name, StringComparison.OrdinalIgnoreCase));
            if (brand == null) continue;

            var page = 1;
            while (true)
            {
                var pageNo = page;
                var products = await Maxio(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = f!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = pageNo,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var p in products.Select(x => x.Product))
                {
                    if (p?.Id == null || p.Handle == null || p.ArchivedAt != null) continue;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.Description,
                        p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value, brand));
                }
                if (products.Count < PageSize) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
        }
        return new PlanListResponse(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlanByHandle(string handle, CancellationToken ct)
    {
        var plans = await OfferedPlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(404, $"'{handle}' is not a plan this shop offers.");
    }

    // -------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string identity, string handle, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var plan = await RequireOfferedPlanByHandle(handle, c);
            var customerId = await ResolveCustomerAsync(identity, c);

            // a shopper may hold several plans, but not the same plan twice
            var held = await Maxio(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, PerPage = 200 }, cancellationToken: c));
            if (held.Any(s => s.Subscription?.Product?.Handle == plan.Handle && !IsEnded(s.Subscription.State)))
                throw new BillingException(409, $"You already have a live subscription to plan '{plan.Handle}'.");

            var claimKey = $"sub:{identity.ToLowerInvariant()}:{plan.Handle}";
            var reference = Guid.NewGuid().ToString("N");
            if (!await TryClaimAsync(claimKey, reference))
                throw new BillingException(409, "A subscription to this plan is already being created.");

            SubscriptionResponse created;
            try
            {
                try
                {
                    created = await CreateSubscriptionAsync(plan.Handle, customerId, reference, CollectionMethod.Remittance, c);
                }
                catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase))
                {
                    created = await CreateSubscriptionAsync(plan.Handle, customerId, reference, CollectionMethod.Invoice, c);
                }
            }
            catch
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
            await ReleaseClaimAsync(claimKey); // the live-plan check now refuses a duplicate
            return ToDto(created.Subscription, null);
        });

    private async Task<SubscriptionResponse> CreateSubscriptionAsync(string planHandle, int customerId, string reference,
        CollectionMethod method, CancellationToken ct)
    {
        try
        {
            return await Maxio(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    }
                }
            }, cancellationToken: ct));
        }
        catch (BillingException ex) when (ex.Unknown)
        {
            // the write may have landed: look it up by the reference we sent
            var found = await FindByReferenceAsync(reference, ct);
            if (found != null) return found;
            throw;
        }
    }

    private async Task<SubscriptionResponse?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            return null;
        }
    }

    private async Task<int> ResolveCustomerAsync(string identity, CancellationToken ct)
    {
        var existing = await ReadCustomerOrNullAsync(identity, ct);
        if (existing != null) return existing.Value;

        var key = $"cust:{identity.ToLowerInvariant()}";
        if (!await TryClaimAsync(key, identity))
        {
            // somebody else is creating it: re-read
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(300, ct);
                existing = await ReadCustomerOrNullAsync(identity, ct);
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "Your billing account is being created, try again shortly.");
        }

        var user = await _users.FindByNameAsync(identity);
        var email = user?.Email ?? identity;
        var local = email.Split('@')[0];
        try
        {
            var created = await Maxio(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Customer",
                        Email = email,
                        Reference = identity,
                    }
                }
            }, cancellationToken: ct));
            return created.Customer?.Id ?? throw new BillingException(502, "Billing did not return the new customer.");
        }
        catch (BillingException ex) when (ex.Unknown)
        {
            var again = await ReadCustomerOrNullAsync(identity, ct);
            if (again != null) return again.Value;
            await ReleaseClaimAsync(key);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    private async Task<int?> ReadCustomerOrNullAsync(string identity, CancellationToken ct)
    {
        try
        {
            var r = await Maxio(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct));
            return r.Customer?.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------ subscription read

    public Task<SubscriptionDto> GetSubscriptionAsync(string identity, int subscriptionId, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var sub = await OwnedSubscriptionAsync(identity, subscriptionId, c);
            var paid = await IsPaidAsync(sub, c);
            return ToDto(sub, paid);
        });

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "Billing did not report the balance of this subscription.");
        if (sub.BalanceInCents.Value != 0) return false;

        var page = 1;
        while (true)
        {
            var pageNo = page;
            var invoices = await Maxio(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = pageNo,
                PerPage = PageSize,
            }, cancellationToken: ct));
            foreach (var inv in invoices.Invoices ?? [])
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            var count = invoices.Invoices?.Count ?? 0;
            if (count < PageSize) return true;
            if (++page > MaxPages) return false; // never "paid" from a cut read
        }
    }

    // --------------------------------------------------------- status changes

    public Task<SubscriptionDto> PauseAsync(string identity, int id, CancellationToken ct) =>
        Transition(identity, id, ct, c => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string identity, int id, CancellationToken ct) =>
        Transition(identity, id, ct, c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> CancelAsync(string identity, int id, CancellationToken ct) =>
        Transition(identity, id, ct, c => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string identity, int id, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var sub = await OwnedSubscriptionAsync(identity, id, c);
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "Only a cancelled subscription can be restarted.");
            await WriteThenVerify(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, cancellationToken: c),
                s => s.State != SubscriptionState.Canceled, id, c);
            return ToDto(await ReadAsync(id, c), null);
        });

    private Task<SubscriptionDto> Transition(string identity, int id, CancellationToken ct,
        Func<CancellationToken, Task<SubscriptionResponse>> write, Func<Subscription, bool> done) =>
        Bounded(Budget, ct, async c =>
        {
            await OwnedSubscriptionAsync(identity, id, c);
            await WriteThenVerify(() => write(c), done, id, c);
            return ToDto(await ReadAsync(id, c), null);
        });

    /// <summary>Runs a write; when its outcome is unknown or Maxio refuses a repeat, re-reads the subscription to settle it.</summary>
    private async Task WriteThenVerify(Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> done, int id, CancellationToken ct)
    {
        try
        {
            await Maxio(write);
        }
        catch (BillingException ex) when (ex.Unknown || ex.StatusCode == 422)
        {
            var now = await ReadOrNullAsync(id, ct);
            if (now != null && done(now)) return; // the effect is there
            if (ex.Unknown) throw new BillingException(502, "The outcome of the change is unknown; check the subscription before retrying.", ex);
            throw;
        }
    }

    // ----------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string identity, int id, string handle, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var sub = await OwnedSubscriptionAsync(identity, id, c);
            var plan = await RequireOfferedPlanByHandle(handle, c);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "The subscription is already on that plan.");

            bool OnPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                try
                {
                    await WriteThenVerify(() => MigrateAsync(id, plan.Handle, true, c), OnPlan, id, c);
                }
                catch (BillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("prorat", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteThenVerify(() => MigrateAsync(id, plan.Handle, false, c), OnPlan, id, c);
                }
            }
            else
            {
                await WriteThenVerify(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: c), OnPlan, id, c);
            }

            var after = await ReadAsync(id, c);
            if (!OnPlan(after))
                throw new BillingException(502, "Billing did not move the subscription to the new plan.");
            return ToDto(after, null);
        });

    private Task<SubscriptionResponse> MigrateAsync(int id, string handle, bool preservePeriod, CancellationToken ct) =>
        _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
        {
            SubscriptionId = id,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
            },
        }, cancellationToken: ct);

    // ------------------------------------------------------------------ usage

    public Task<UsageDto> UsageAsync(string identity, int id, DateTime day, CancellationToken ct) =>
        Bounded(UsageBudget, ct, async c =>
        {
            await OwnedSubscriptionAsync(identity, id, c);
            var comps = await Maxio(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c));

            var since = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
            var until = since.AddDays(1);
            var result = new List<UsageComponentDto>();
            var truncated = false;
            foreach (var comp in comps.Select(x => x.Component))
            {
                if (comp?.ComponentId == null) continue;
                if (comp.Kind != ComponentKind.MeteredComponent && comp.Kind != ComponentKind.PrepaidUsageComponent) continue;

                decimal sum = 0;
                var page = 1;
                while (true)
                {
                    var pageNo = page;
                    var usages = await Maxio(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(comp.ComponentId.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = pageNo,
                        PerPage = PageSize,
                    }, cancellationToken: c));
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u.Quantity == null) continue;
                        if (u.Quantity.TryGetInt(out var qi)) sum += qi;
                        else if (u.Quantity.TryGetString(out var qs) &&
                                 decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) sum += qd;
                    }
                    if (usages.Count < PageSize) break;
                    if (++page > MaxPages) { truncated = true; break; }
                }
                result.Add(new UsageComponentDto(comp.ComponentId.Value, comp.Name, comp.UnitName, sum));
            }
            return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Sum(r => r.Quantity), truncated);
        });

    // ----------------------------------------------------------------- staff

    public async Task<string?> BrandNameByIdAsync(int id, CancellationToken ct) =>
        (await _brands.GetByIdAsync(id, ct))?.Brand;

    public Task<PlanDto> CreatePlanAsync(string name, decimal price, string brand, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var catalogBrand = (await _brands.ListAsync(c)).FirstOrDefault(b => string.Equals(b.Brand, brand, StringComparison.OrdinalIgnoreCase));
            if (catalogBrand == null) throw new BillingException(400, $"'{brand}' is not a brand in the shop's catalog.");
            var cents = price * 100m;
            if (price <= 0 || cents != decimal.Truncate(cents))
                throw new BillingException(400, "price must be greater than zero with at most two decimals.");
            var handle = Slug(name);
            if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

            var familyId = await FamilyIdAsync(catalogBrand.Brand, c);

            var claimKey = $"plan:{handle}";
            if (!await TryClaimAsync(claimKey, handle))
                throw new BillingException(409, $"A plan with handle '{handle}' already exists or is being created.");
            try
            {
                var created = await Maxio(() => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: c));
                var p = created.Product;
                return new PlanDto(p?.Id ?? 0, p?.Handle ?? handle, p?.Name ?? name, p?.Description, p?.PriceInCents ?? (long)cents, 1, "month", catalogBrand.Brand);
            }
            catch (BillingException ex) when (ex.Unknown)
            {
                var found = await ReadProductByHandleOrNull(handle, c);
                if (found?.Product?.Id != null)
                {
                    var p = found.Product;
                    return new PlanDto(p.Id!.Value, p.Handle ?? handle, p.Name ?? name, p.Description, p.PriceInCents ?? (long)cents, 1, "month", catalogBrand.Brand);
                }
                await ReleaseClaimAsync(claimKey);
                throw;
            }
            catch
            {
                await ReleaseClaimAsync(claimKey);
                throw;
            }
        });

    private async Task<ProductResponse?> ReadProductByHandleOrNull(string handle, CancellationToken ct)
    {
        try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
        catch (Exception ex) when (ex is SdkException) { return null; }
    }

    private async Task<int> FamilyIdAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Maxio(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(x => x.ProductFamily)
                .FirstOrDefault(f => f?.Id != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var id = await Find();
        if (id != null) return id.Value;

        var key = $"family:{brand.ToLowerInvariant()}";
        if (!await TryClaimAsync(key, brand))
        {
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(300, ct);
                id = await Find();
                if (id != null) return id.Value;
            }
            throw new BillingException(409, "The plan family for this brand is being created, try again shortly.");
        }
        try
        {
            var created = await Maxio(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) },
                }
            }, cancellationToken: ct));
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing did not return the new product family.");
        }
        catch (BillingException ex) when (ex.Unknown)
        {
            id = await Find();
            if (id != null) return id.Value;
            await ReleaseClaimAsync(key);
            throw;
        }
        catch
        {
            await ReleaseClaimAsync(key);
            throw;
        }
    }

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var plans = await OfferedPlansAsync(c);
            if (plans.Plans.All(p => p.Id != planId))
                throw new BillingException(404, $"Plan {planId} is not a plan this shop offers.");
            currency = currency.Trim().ToUpperInvariant();

            var product = await Maxio(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c));
            var pricePointId = product.Product?.DefaultProductPricePointId
                ?? throw new BillingException(502, "Billing did not report the plan's default price point.");

            Task<ProductPricePointResponse> ReadPoint() => Maxio(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: c));

            var point = await ReadPoint();
            var existing = point.PricePoint?.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (existing?.Id != null)
            {
                await Maxio(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price }],
                    }
                }, cancellationToken: c));
                return new CurrencyPriceDto(planId, currency, price);
            }

            if (price != decimal.Truncate(price))
                throw new BillingException(400, "A first price in a currency must be a whole number of units; billing cannot create a fractional one.");

            var key = $"cprice:{planId}:{currency}";
            if (!await TryClaimAsync(key, currency))
                throw new BillingException(409, "This currency price is already being created.");
            try
            {
                await Maxio(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }],
                    }
                }, cancellationToken: c));
            }
            catch (BillingException ex) when (ex.Unknown)
            {
                var again = await ReadPoint();
                if (again.PricePoint?.CurrencyPrices?.Any(cp => string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase)) != true)
                    throw;
            }
            finally
            {
                await ReleaseClaimAsync(key);
            }
            return new CurrencyPriceDto(planId, currency, price);
        });

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateTime date, CancellationToken ct) =>
        Bounded(Budget, ct, async c =>
        {
            var sub = await ReadAsync(id, c);
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Expired)
                throw new BillingException(409, $"A subscription that is {sub.State} is not billed, so it has no next billing date.");

            var anchor = sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt;
            var offset = anchor?.Offset ?? TimeSpan.Zero;
            var timeOfDay = anchor?.TimeOfDay ?? TimeSpan.FromHours(12);
            var target = new DateTimeOffset(date.Date + timeOfDay, offset);
            var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
            if (target.Date < today)
                throw new BillingException(400, "The next billing date cannot be in the past.");

            bool Matches(Subscription s) => (s.CurrentPeriodEndsAt ?? s.NextAssessmentAt)?.Date == target.Date;
            await WriteThenVerify(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
            }, cancellationToken: c), Matches, id, c);

            var after = await ReadAsync(id, c);
            if (!Matches(after))
                throw new BillingException(502, "Billing did not record the new next billing date.");
            return ToDto(after, null);
        });

    // ---------------------------------------------------------------- helpers

    private async Task<Subscription> OwnedSubscriptionAsync(string identity, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadAsync(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        var r = await Maxio(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Billing returned no subscription.");
    }

    private async Task<Subscription?> ReadOrNullAsync(int id, CancellationToken ct)
    {
        try { return await ReadAsync(id, ct); } catch (BillingException) { return null; }
    }

    private static bool IsEnded(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(Subscription? s, bool? paid) => new(
        s?.Id ?? 0, s?.State?.Value, s?.Product?.Handle, s?.Product?.Name, paid, s?.BalanceInCents,
        (s?.CurrentPeriodEndsAt ?? s?.NextAssessmentAt)?.ToString("O", CultureInfo.InvariantCulture));

    private static string Slug(string value) =>
        Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private async Task<bool> TryClaimAsync(string key, string reference)
    {
        _claims.BillingClaims.Add(new BillingClaim(key, reference));
        try
        {
            await _claims.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            foreach (var e in _claims.ChangeTracker.Entries<BillingClaim>().ToList())
                e.State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string key)
    {
        var claim = await _claims.BillingClaims.FindAsync(key);
        if (claim == null) return;
        _claims.BillingClaims.Remove(claim);
        await _claims.SaveChangesAsync();
    }

    private static async Task<T> Bounded<T>(TimeSpan budget, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    /// <summary>Runs one SDK call and turns every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Maxio<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Describe(ex);
            _logger.LogWarning("Maxio {Method} answered {Status}: {Reason}", ex.Method, status, reason);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, "Billing returned a response that could not be processed.", ex) { Unknown = true };
            if (status is 401 or 403) throw new BillingException(502, "Billing is unavailable.", ex);
            if (status == 429) throw new BillingException(503, "Billing is busy, try again shortly.", ex);
            if (status is >= 400 and < 500) throw new BillingException(status, reason, ex);
            throw new BillingException(502, "Billing is unavailable.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new BillingException(502, "Billing did not answer.", ex) { Unknown = true };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new BillingException(502, "Billing is unreachable.", ex) { Unknown = true };
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing is unavailable.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Raw(e.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : RawOf(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var l) ? JsonSerializer.Serialize(l) : RawOf(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var l) ? Flatten(l.Errors) : RawOf(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var l) ? Flatten(l.Errors) : RawOf(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var l) ? JsonSerializer.Serialize(l) : RawOf(e.Error),
            ApiException<ListProductsForProductFamilyError> e => e.Error.TryGetString(out var l) ? l : RawOf(e.Error),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? $"Billing refused the request (HTTP {(int)ex.StatusCode})." : text!;

        static string Flatten(IReadOnlyDictionary<string, JsonElement>? errors)
        {
            if (errors == null) return string.Empty;
            var parts = new List<string>();
            foreach (var (field, value) in errors)
            {
                var messages = value.ValueKind == JsonValueKind.Array
                    ? value.EnumerateArray().Select(v => v.ToString()).Distinct()
                    : new[] { value.ToString() };
                parts.Add($"{field}: {string.Join(", ", messages)}");
            }
            return string.Join("; ", parts);
        }

        static string RawOf(ApiError e) => e.TryGetRawError(out var raw) ? Raw(raw) : string.Empty;
        static string Raw(RawError raw)
        {
            var s = raw.ReadAsString();
            return s.Length > 300 ? s[..300] : s;
        }
    }
}
