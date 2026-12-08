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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.BillingEndpoints;
using Microsoft.Extensions.Logging;
using Sdk = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing endpoints. Every failure the app cannot recover from is raised as a
/// <see cref="BillingException"/> carrying the 4xx/5xx status and the reason.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 10;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IRepository<CatalogBrand> brands,
        ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public Task<(List<PlanDto> Plans, bool Truncated)> ListPlans(CancellationToken ct) =>
        Budgeted(ct, c => OfferedPlans(c));

    // -------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string buyer, string? planHandle, CancellationToken ct) =>
        Budgeted(ct, c => SubscribeCore(buyer, planHandle, c));

    private async Task<SubscriptionDto> SubscribeCore(string buyer, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "planHandle is required.");
        }

        var plan = await FindOffered(planHandle, ct);
        var site = await ReadSite(ct);
        var customerId = await EnsureCustomer(buyer, ct);

        // No card details are collected, so the subscription is billed by invoice / remittance.
        var method = site.RelationshipInvoicingEnabled == true
            ? Sdk.Enums.CollectionMethod.Remittance
            : Sdk.Enums.CollectionMethod.Invoice;

        var link = new MaxioSubscriptionLink
        {
            BuyerId = buyer,
            PlanHandle = plan.Handle!,
            Reference = Guid.NewGuid().ToString("N")
        };

        // Claim first: a second request for the same plan is refused here, before it reaches Maxio.
        if (!await TryClaim(link, ct))
        {
            await RefuseSecondSubscription(buyer, plan.Handle!, ct);
        }

        Sdk.Subscription? created;
        try
        {
            created = (await Call<Sdk.SubscriptionResponse, CreateSubscriptionError>(
                c => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new Sdk.CreateSubscriptionRequest
                    {
                        Subscription = new Sdk.CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = link.Reference
                        }
                    }
                }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e),
                ct)).Subscription;
        }
        catch (MaxioUnknownOutcomeException)
        {
            // The connection failed: settle by looking the subscription up by the reference we sent.
            created = await FindByReference(link.Reference, ct);
            if (created is null)
            {
                await Release(link);
                throw;
            }
        }
        catch (BillingException)
        {
            await Release(link);
            throw;
        }

        if (created?.Id is null)
        {
            await Release(link);
            throw new BillingException(502, "The billing provider did not return the new subscription.");
        }

        link.MaxioSubscriptionId = created.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Buyer subscribed to plan {Plan} as subscription {Id}", plan.Handle, created.Id);
        return await ToDto(created, ct);
    }

    private async Task RefuseSecondSubscription(string buyer, string planHandle, CancellationToken ct)
    {
        var existing = await _db.MaxioSubscriptionLinks.FirstOrDefaultAsync(
            l => l.BuyerId == buyer && l.PlanHandle == planHandle, ct);
        if (existing is not null && existing.MaxioSubscriptionId is null && IsStale(existing.ClaimedAtUtc))
        {
            // A claim that never completed: settle it from Maxio, or clear it so the shopper can retry.
            var found = await FindByReference(existing.Reference, ct);
            if (found?.Id is not null)
            {
                existing.MaxioSubscriptionId = found.Id;
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                _db.Remove(existing);
                await _db.SaveChangesAsync(ct);
                throw new BillingException(409, "An earlier subscribe attempt did not complete and was cleared; please try again.");
            }
        }
        throw new BillingException(409, existing?.MaxioSubscriptionId is null
            ? "A subscription to this plan is already being created."
            : "You already have a subscription to this plan; restart or switch it instead.");
    }

    private async Task<int> EnsureCustomer(string buyer, CancellationToken ct)
    {
        var claim = new MaxioCustomerLink { BuyerId = buyer };
        if (await TryClaim(claim, ct))
        {
            int id;
            try
            {
                id = await FindOrCreateCustomer(buyer, ct);
            }
            catch (BillingException)
            {
                await Release(claim);
                throw;
            }
            claim.MaxioCustomerId = id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return id;
        }

        var existing = await _db.MaxioCustomerLinks.FirstAsync(l => l.BuyerId == buyer, ct);
        if (existing.MaxioCustomerId is not null)
        {
            return existing.MaxioCustomerId.Value;
        }

        // Someone else is mid-create (or died): look Maxio up by the reference.
        var found = await ReadCustomerIdByReference(buyer, ct);
        if (found is not null)
        {
            existing.MaxioCustomerId = found;
            await _db.SaveChangesAsync(ct);
            return found.Value;
        }
        if (IsStale(existing.ClaimedAtUtc))
        {
            _db.Remove(existing);
            await _db.SaveChangesAsync(ct);
        }
        throw new BillingException(409, "Your billing account is being set up; please try again in a moment.");
    }

    private async Task<int> FindOrCreateCustomer(string buyer, CancellationToken ct)
    {
        var known = await ReadCustomerIdByReference(buyer, ct);
        if (known is not null)
        {
            return known.Value;
        }

        var at = buyer.IndexOf('@');
        var first = at > 0 ? buyer[..at] : buyer;
        try
        {
            var created = await Call<Sdk.CustomerResponse, CreateCustomerError>(
                c => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new Sdk.CreateCustomerRequest
                    {
                        Customer = new Sdk.CreateCustomer
                        {
                            FirstName = first,
                            LastName = "Shopper",
                            Email = buyer,
                            Reference = buyer
                        }
                    }
                }, cancellationToken: c),
                e => e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b) : RawReason(e),
                ct);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing provider did not return the new customer.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            return await ReadCustomerIdByReference(buyer, ct) ?? throw new BillingException(502,
                "The billing provider did not confirm the customer; please try again.");
        }
    }

    private async Task<int?> ReadCustomerIdByReference(string buyer, CancellationToken ct)
    {
        try
        {
            var r = await CallRaw(c => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = buyer }, cancellationToken: c), ct);
            return r.Customer?.Id;
        }
        catch (BillingException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Sdk.Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call<Sdk.SubscriptionResponse, FindSubscriptionError>(
                c => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: c),
                RawReason, ct);
            return r.Subscription;
        }
        catch (BillingException e) when (e.StatusCode == 404 && e is not MaxioUnknownOutcomeException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------- read

    public Task<SubscriptionDto> GetSubscription(string buyer, int id, CancellationToken ct) =>
        Budgeted(ct, async c => await ToDto(await ReadOwned(buyer, id, c), c));

    // ------------------------------------------------------------ transitions

    public Task<SubscriptionDto> Pause(string buyer, int id, CancellationToken ct) =>
        Budgeted(ct, c => Transition(buyer, id, _ => null,
            w => Call<Sdk.SubscriptionResponse, PauseSubscriptionError>(
                x => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id },
                    cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e), w),
            s => StateIs(s, "on_hold"), c));

    public Task<SubscriptionDto> Resume(string buyer, int id, CancellationToken ct) =>
        Budgeted(ct, c => Transition(buyer, id, _ => null,
            w => Call<Sdk.SubscriptionResponse, ResumeSubscriptionError>(
                x => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id },
                    cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e), w),
            s => !StateIs(s, "on_hold"), c));

    public Task<SubscriptionDto> Cancel(string buyer, int id, CancellationToken ct) =>
        Budgeted(ct, c => Transition(buyer, id,
            s => StateIs(s, "canceled") ? "The subscription is already canceled." : null,
            w => Call<Sdk.SubscriptionResponse, CancelSubscriptionError>(
                x => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                    cancellationToken: x),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? JsonSerializer.Serialize(b) : RawReason(e), w),
            s => StateIs(s, "canceled"), c));

    public Task<SubscriptionDto> Restart(string buyer, int id, CancellationToken ct) =>
        Budgeted(ct, c => Transition(buyer, id,
            s => StateIs(s, "canceled") ? null : $"Only a canceled subscription can be restarted (it is {s.State?.Value}).",
            w => Call<Sdk.SubscriptionResponse, ReactivateSubscriptionError>(
                x => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // Keep what the shopper owes: by default Maxio forgives the balance on reactivation.
                    Body = new Sdk.ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e), w),
            s => !StateIs(s, "canceled"), c));

    private async Task<SubscriptionDto> Transition(string buyer, int id, Func<Sdk.Subscription, string?> precheck,
        Func<CancellationToken, Task<Sdk.SubscriptionResponse>> write, Func<Sdk.Subscription, bool> done,
        CancellationToken ct)
    {
        var current = await ReadOwned(buyer, id, ct);
        var conflict = precheck(current);
        if (conflict is not null)
        {
            throw new BillingException(409, conflict);
        }

        Sdk.Subscription? result;
        try
        {
            result = (await write(ct)).Subscription;
        }
        catch (MaxioUnknownOutcomeException)
        {
            // The write may have landed: re-read instead of reporting a failure.
            var reread = await ReadSub(id, ct);
            if (!done(reread))
            {
                throw;
            }
            result = reread;
        }

        return await ToDto(result ?? throw new BillingException(502, "The billing provider returned no subscription."), ct);
    }

    // ----------------------------------------------------------------- switch

    public Task<SubscriptionDto> Switch(string buyer, int id, string? planHandle, CancellationToken ct) =>
        Budgeted(ct, c => SwitchCore(buyer, id, planHandle, c));

    private async Task<SubscriptionDto> SwitchCore(string buyer, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(400, "planHandle is required.");
        }
        var current = await ReadOwned(buyer, id, ct);
        var plan = await FindOffered(planHandle, ct);
        if (current.Product?.Handle == plan.Handle)
        {
            throw new BillingException(409, "The subscription is already on that plan.");
        }

        var oldLink = await _db.MaxioSubscriptionLinks.FirstAsync(l => l.BuyerId == buyer && l.MaxioSubscriptionId == id, ct);
        var newLink = new MaxioSubscriptionLink
        {
            BuyerId = buyer,
            PlanHandle = plan.Handle!,
            Reference = oldLink.Reference,
            MaxioSubscriptionId = id
        };
        // Claim the target plan first: a shopper holds one subscription per plan.
        if (!await TryClaim(newLink, ct))
        {
            throw new BillingException(409, "You already have a subscription to that plan.");
        }

        Sdk.Subscription? result;
        try
        {
            try
            {
                result = StateIs(current, "active") || StateIs(current, "trialing")
                    ? (await Call<Sdk.SubscriptionResponse, MigrateSubscriptionProductError>(
                        c => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new Sdk.SubscriptionProductMigrationRequest
                            {
                                Migration = new Sdk.SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e),
                        ct)).Subscription
                    // Any other state (canceled included) changes product through an update, and stays in that state.
                    : (await Call<Sdk.SubscriptionResponse, UpdateSubscriptionError>(
                        c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new Sdk.UpdateSubscriptionRequest
                            {
                                Subscription = new Sdk.UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: c),
                        e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e),
                        ct)).Subscription;
            }
            catch (MaxioUnknownOutcomeException)
            {
                var reread = await ReadSub(id, ct);
                if (reread.Product?.Handle != plan.Handle)
                {
                    throw;
                }
                result = reread;
            }

            if (result?.Product?.Handle != plan.Handle)
            {
                // The write answered, but the plan did not change: do not report a switch that did not happen.
                result = await ReadSub(id, ct);
                if (result.Product?.Handle != plan.Handle)
                {
                    throw new BillingException(502, "The billing provider did not move the subscription to that plan.");
                }
            }
        }
        catch (BillingException)
        {
            await Release(newLink);
            throw;
        }

        _db.Remove(oldLink);
        await _db.SaveChangesAsync(CancellationToken.None);
        return await ToDto(result, ct);
    }

    // ------------------------------------------------------------------ usage

    public Task<UsageResponse> GetUsage(string buyer, int id, string? date, CancellationToken ct) =>
        Budgeted(ct, c => GetUsageCore(buyer, id, date, c));

    private async Task<UsageResponse> GetUsageCore(string buyer, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd.");
        }
        await ReadOwned(buyer, id, ct);

        var components = await CallRaw(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        foreach (var component in components.Select(x => x.Component).Where(x => x is not null))
        {
            var kind = component!.Kind;
            var metered = kind is not null && (kind == Sdk.Enums.ComponentKind.MeteredComponent
                                               || kind == Sdk.Enums.ComponentKind.PrepaidUsageComponent);
            if (!metered || component.ComponentId is null || component.ArchivedAt is not null)
            {
                continue;
            }

            decimal total = 0;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var p = page;
                var usages = await CallRaw(c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = component.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: c), ct);

                foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
                {
                    var quantity = ParseQuantity(u!);
                    total += quantity;
                    response.Usage.Add(new UsageLineDto
                    {
                        UsageId = u!.Id,
                        ComponentId = u.ComponentId ?? component.ComponentId,
                        ComponentHandle = u.ComponentHandle ?? component.ComponentHandle,
                        ComponentName = component.Name,
                        Quantity = quantity,
                        Memo = u.Memo,
                        CreatedAt = u.CreatedAt
                    });
                }

                if (usages.Count < PageSize)
                {
                    break;
                }
                if (page == MaxUsagePages)
                {
                    response.Truncated = true;
                }
            }
            response.TotalByComponent[component.ComponentHandle ?? component.ComponentId.Value.ToString(CultureInfo.InvariantCulture)] = total;
        }
        return response;
    }

    private static decimal ParseQuantity(Sdk.Usage usage)
    {
        if (usage.Quantity is { } q)
        {
            if (q.TryGetInt(out var i))
            {
                return i;
            }
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
            {
                return d;
            }
        }
        throw new BillingException(502, "The billing provider returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------ admin: plans

    public Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, CancellationToken ct) =>
        Budgeted(ct, c => CreatePlanCore(name, monthlyPrice, brandId, c));

    private async Task<PlanDto> CreatePlanCore(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(400, "name is required.");
        }
        var cents = monthlyPrice * 100m;
        if (monthlyPrice <= 0 || cents != decimal.Truncate(cents) || cents > long.MaxValue)
        {
            throw new BillingException(400, "monthlyPrice must be positive and have at most two decimals.");
        }
        var brand = await _brands.GetByIdAsync(brandId, ct);
        if (brand is null)
        {
            throw new BillingException(422, $"Brand {brandId} is not in the catalog.");
        }
        var handle = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0)
        {
            throw new BillingException(400, "name must contain letters or digits.");
        }

        var families = await CallRaw(c => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(),
            cancellationToken: c), ct);
        var active = families.Select(f => f.ProductFamily).Where(f => f?.Id is not null && f.ArchivedAt is null).ToList();
        if (active.Count == 0)
        {
            throw new BillingException(422, "The billing site has no product family to add the plan to.");
        }
        // No setting names a family, so a new plan joins the family that already holds the most offered plans
        // (the lowest id wins a tie); with a single family there is nothing to choose.
        if (active.Count > 1)
        {
            var (offered, _) = await OfferedPlans(ct);
            var counts = offered.Where(p => p.FamilyId is not null).GroupBy(p => p.FamilyId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());
            active = active.OrderByDescending(f => counts.GetValueOrDefault(f!.Id!.Value)).ThenBy(f => f!.Id).ToList();
        }

        var claim = new PlanBrandLink { Handle = handle, CatalogBrandId = brandId };
        if (!await TryClaim(claim, ct))
        {
            throw new BillingException(409, $"A plan with handle '{handle}' already exists or is being created.");
        }

        Sdk.Product? product;
        try
        {
            try
            {
                product = (await Call<Sdk.ProductResponse, CreateProductError>(
                    c => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = active[0]!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new Sdk.CreateOrUpdateProductRequest
                        {
                            Product = new Sdk.CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Description = name.Trim(),
                                PriceInCents = (long)cents,
                                Interval = 1,
                                IntervalUnit = Sdk.Enums.IntervalUnit.Month,
                                Handle = handle
                            }
                        }
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e),
                    ct)).Product;
            }
            catch (MaxioUnknownOutcomeException)
            {
                try
                {
                    product = (await CallRaw(c => _client.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), ct)).Product;
                }
                catch (BillingException e) when (e.StatusCode == 404)
                {
                    product = null;
                }
                if (product is null)
                {
                    throw;
                }
            }
            if (product?.Id is null)
            {
                throw new BillingException(502, "The billing provider did not return the new plan.");
            }
        }
        catch (BillingException)
        {
            await Release(claim);
            throw;
        }

        claim.MaxioProductId = product.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToPlan(product, brandId);
    }

    public Task<CurrencyPriceResponse> AddCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct) =>
        Budgeted(ct, c => AddCurrencyPriceCore(planId, currency, price, c));

    private async Task<CurrencyPriceResponse> AddCurrencyPriceCore(int planId, string? currency, decimal price, CancellationToken ct)
    {
        var code = currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code) || code.Length != 3 || !code.All(char.IsAsciiLetter))
        {
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        }
        if (price <= 0 || price != decimal.Truncate(price) || price > int.MaxValue)
        {
            throw new BillingException(400, "price must be a positive whole number.");
        }

        var product = (await CallRaw(c => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId },
            cancellationToken: c), ct)).Product;
        if (product is null || product.ArchivedAt is not null)
        {
            throw new BillingException(404, $"Plan {planId} was not found.");
        }
        var plans = await OfferedPlans(ct);
        if (!plans.Plans.Any(p => p.Handle == product.Handle))
        {
            throw new BillingException(plans.Truncated ? 503 : 404, plans.Truncated
                ? "The plan catalog is too large to verify the plan."
                : $"Plan {planId} was not found.");
        }
        if (product.DefaultProductPricePointId is not { } pricePointId)
        {
            throw new BillingException(422, "The plan has no default price point to price.");
        }

        var site = await ReadSite(ct);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase)
            || site.NonPrimaryCurrencies?.Contains(code, StringComparer.OrdinalIgnoreCase) != true)
        {
            throw new BillingException(422, $"Currency {code} is not one of the site's additional currencies.");
        }

        var claim = new PlanCurrencyPriceLink { MaxioProductId = planId, Currency = code };
        if (!await TryClaim(claim, ct))
        {
            throw new BillingException(409, $"Plan {planId} already has a price in {code} (or one is being added).");
        }

        Sdk.CurrencyPrice? stored;
        try
        {
            try
            {
                var r = await Call<Sdk.CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    c => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new Sdk.CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new Sdk.CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = (int)price,
                                    Role = Sdk.Enums.CurrencyPriceRole.Baseline
                                }
                            ]
                        }
                    }, cancellationToken: c),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b) : RawReason(e),
                    ct);
                stored = r.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
            }
            catch (MaxioUnknownOutcomeException)
            {
                var points = await CallRaw(c => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                {
                    ProductId = planId,
                    CurrencyPrices = true,
                    PerPage = 200
                }, cancellationToken: c), ct);
                stored = points.PricePoints?.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?
                    .FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (stored is null)
                {
                    throw;
                }
            }
            if (stored is null)
            {
                throw new BillingException(502, "The billing provider did not confirm the currency price.");
            }
        }
        catch (BillingException)
        {
            await Release(claim);
            throw;
        }

        return new CurrencyPriceResponse
        {
            PlanId = planId,
            Currency = stored.Currency,
            Price = stored.Price,
            FormattedPrice = stored.FormattedPrice
        };
    }

    // --------------------------------------------------- admin: next billing

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) =>
        Budgeted(ct, c => SetNextBillingDateCore(id, date, c));

    private async Task<SubscriptionDto> SetNextBillingDateCore(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new BillingException(400, "date must be in the future.");
        }
        var current = await ReadSub(id, ct);
        if (StateIs(current, "canceled") || StateIs(current, "expired"))
        {
            throw new BillingException(409, $"A {current.State?.Value} subscription is not billed.");
        }

        // Noon UTC falls on the same calendar day in every site time zone from UTC-12 to UTC+11.
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        Sdk.Subscription result;
        try
        {
            result = (await Call<Sdk.SubscriptionResponse, UpdateSubscriptionError>(
                c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new Sdk.UpdateSubscriptionRequest { Subscription = new Sdk.UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: c),
                e => e.TryGetErrorListResponse1(out var b) ? string.Join("; ", b.Errors) : RawReason(e),
                ct)).Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
        }
        catch (MaxioUnknownOutcomeException)
        {
            result = await ReadSub(id, ct);
            if (!BillsOn(result, date))
            {
                throw;
            }
        }

        if (!BillsOn(result, date))
        {
            result = await ReadSub(id, ct);
            if (!BillsOn(result, date))
            {
                throw new BillingException(502,
                    $"The billing provider did not move the next billing date to {date:yyyy-MM-dd}.");
            }
        }
        return await ToDto(result, ct);
    }

    private static bool BillsOn(Sdk.Subscription s, DateOnly date) =>
        (s.NextAssessmentAt is { } a && DateOnly.FromDateTime(a.UtcDateTime) == date)
        || (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.UtcDateTime) == date);

    // ---------------------------------------------------------------- helpers

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var p = page;
            var products = await CallRaw(c => _client.Products.ListProducts(new ListProductsRequest
            {
                Page = p,
                PerPage = PageSize
            }, cancellationToken: c), ct);

            plans.AddRange(products.Select(x => x.Product).Where(x => x is not null && x.ArchivedAt is null)
                .Select(x => ToPlan(x!, null)));
            if (products.Count < PageSize)
            {
                break;
            }
            if (page == MaxPlanPages)
            {
                truncated = true;
            }
        }

        var brandByHandle = await _db.PlanBrandLinks.AsNoTracking().ToDictionaryAsync(l => l.Handle, l => l.CatalogBrandId, ct);
        foreach (var plan in plans.Where(x => x.Handle is not null && brandByHandle.ContainsKey(x.Handle)))
        {
            plan.BrandId = brandByHandle[plan.Handle!];
        }
        return (plans, truncated);
    }

    private async Task<PlanDto> FindOffered(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is not null)
        {
            return plan;
        }
        throw truncated
            ? new BillingException(503, "The plan catalog is too large to verify that plan.")
            : new BillingException(422, $"'{handle}' is not a plan you can subscribe to.");
    }

    private static PlanDto ToPlan(Sdk.Product p, int? brandId) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        BrandId = brandId,
        FamilyId = p.ProductFamily?.Id
    };

    private async Task<Sdk.Site> ReadSite(CancellationToken ct) =>
        (await CallRaw(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site
        ?? throw new BillingException(502, "The billing provider returned no site.");

    private async Task<Sdk.Subscription> ReadSub(int id, CancellationToken ct) =>
        (await CallRaw(c => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id },
            cancellationToken: c), ct)).Subscription
        ?? throw new BillingException(502, "The billing provider returned no subscription.");

    /// <summary>The subscription, only when the caller subscribed through this app (else 404).</summary>
    private async Task<Sdk.Subscription> ReadOwned(string buyer, int id, CancellationToken ct)
    {
        var owned = await _db.MaxioSubscriptionLinks.AsNoTracking()
            .AnyAsync(l => l.BuyerId == buyer && l.MaxioSubscriptionId == id, ct);
        var customer = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.BuyerId == buyer, ct);
        if (!owned || customer?.MaxioCustomerId is null)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
        var sub = await ReadSub(id, ct);
        if (sub.Customer?.Id != customer.MaxioCustomerId)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Sdk.Subscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? throw new BillingException(502, "The billing provider did not report the balance.");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = await IsPaid(s, balance, ct),
            BalanceInCents = balance,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextAssessmentAt = s.NextAssessmentAt
        };
    }

    /// <summary>Paid = nothing owed: no outstanding balance and, on relationship-invoicing sites, no open invoice due.</summary>
    private async Task<bool> IsPaid(Sdk.Subscription s, long balanceInCents, CancellationToken ct)
    {
        if (balanceInCents > 0)
        {
            return false;
        }
        var site = await ReadSite(ct);
        if (site.RelationshipInvoicingEnabled != true || s.Id is null)
        {
            return true;
        }

        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var p = page;
            var invoices = await CallRaw(c => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = Sdk.Enums.InvoiceStatus.Open,
                Page = p,
                PerPage = PageSize
            }, cancellationToken: c), ct);

            foreach (var invoice in invoices.Invoices ?? [])
            {
                if (!decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due))
                {
                    throw new BillingException(502, "The billing provider returned an invoice amount that could not be read.");
                }
                if (due > 0)
                {
                    return false;
                }
            }
            if ((invoices.Invoices?.Count ?? 0) < PageSize)
            {
                return true;
            }
        }
        throw new BillingException(503, "Too many open invoices to determine whether the subscription is paid.");
    }

    private static bool StateIs(Sdk.Subscription s, string state) => s.State?.Value == state;

    private static bool IsStale(DateTime claimedAtUtc) => DateTime.UtcNow - claimedAtUtc > StaleClaim;

    private async Task<bool> TryClaim<T>(T row, CancellationToken ct) where T : class
    {
        _db.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or ArgumentException)
        {
            // The store refused the second claim for the same key (the in-memory store raises
            // ArgumentException for a duplicate key, SQL Server a DbUpdateException).
            _db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release<T>(T row) where T : class
    {
        _db.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------ Maxio call plumbing

    /// <summary>Bounds the whole request, and tells a blown budget apart from the caller giving up.</summary>
    private static async Task<T> Budgeted<T>(CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider took too long to answer.");
        }
    }

    /// <summary>A Case-A call: the operation has its own typed error; <paramref name="describe"/> reads its reason.</summary>
    private Task<T> Call<T, TError>(Func<CancellationToken, Task<T>> op, Func<TError, string?> describe, CancellationToken ct)
        where TError : ApiError =>
        Guard(async () =>
        {
            try
            {
                return await op(ct);
            }
            catch (ApiException<TError> ex)
            {
                throw Translate(ex.StatusCode, describe(ex.Error));
            }
        });

    /// <summary>A Case-B call: the error is a <see cref="RawError"/>.</summary>
    private Task<T> CallRaw<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct) =>
        Guard(async () =>
        {
            try
            {
                return await op(ct);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error.ReadAsString());
            }
        });

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered {Status} with a body that could not be read", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                throw new MaxioUnknownOutcomeException("The billing provider's answer could not be read.", ex);
            }
            throw Translate(ex.StatusCode, null);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio could not be reached");
            throw new MaxioUnknownOutcomeException("The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(HttpStatusCode status, string? reason)
    {
        var code = (int)status;
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        if (code is 401 or 403)
        {
            _logger.LogError("Maxio refused our credentials ({Status})", code);
            return new BillingException(502, "The billing provider is unavailable.");
        }
        if (code == 429)
        {
            return new BillingException(503, "The billing provider is busy; please try again shortly.");
        }
        if (code == 404)
        {
            return new BillingException(404, reason ?? "Not found at the billing provider.");
        }
        if (code is >= 400 and < 500)
        {
            _logger.LogWarning("Maxio refused the request with {Status}: {Reason}", code, reason);
            return new BillingException(code == 400 ? 422 : code, reason ?? "The billing provider refused the request.");
        }
        _logger.LogError("Maxio answered {Status}", code);
        return new BillingException(502, "The billing provider failed to carry out the request.");
    }

    private static string? RawReason(ApiError e) => e.TryGetRawError(out var raw) ? raw.ReadAsString() : null;
}
