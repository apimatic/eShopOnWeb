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
using MaxioAdvancedBilling.Core;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class MaxioBillingService : IMaxioBillingService
{
    /// <summary>Total time one request may spend talking to Maxio (every attempt, every page).</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int ProductPageSize = 200;
    private const int MaxProductPages = 20;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan StaleInFlight = TimeSpan.FromMinutes(5);

    // Writes are never resent by the SDK; unknown outcomes are reconciled by re-reading Maxio.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        CatalogContext db, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<PlanList> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return await GetOfferedPlansAsync(includeArchived: false, cts.Token);
    }

    private async Task<PlanList> GetOfferedPlansAsync(bool includeArchived, CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => BrandFamilyPrefix + b.Id);
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct), null);
        var plans = new List<PlanDto>();
        var truncated = false;

        for (var page = 1; ; page++)
        {
            if (page > MaxProductPages) { truncated = true; break; }
            var products = await Call(() => _client.Products.ListProducts(new ListProductsRequest
            {
                Page = page,
                PerPage = ProductPageSize,
                IncludeArchived = includeArchived ? true : null,
            }, cancellationToken: ct), null);

            foreach (var item in products)
            {
                var p = item.Product;
                if (p is null || p.Id is null || string.IsNullOrEmpty(p.Handle)) continue;
                if (!includeArchived && p.ArchivedAt is not null) continue;
                if (p.RequireCreditCard == true) continue; // a shopper subscribes without card details
                var familyHandle = p.ProductFamily?.Handle;
                if (familyHandle is null || !brands.TryGetValue(familyHandle, out var brand)) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, cents, cents / 100m,
                    site.Site.Currency, brand.Id, brand.Brand));
            }

            if (products.Count < ProductPageSize) break;
        }

        return new PlanList(plans, truncated);
    }

    /// <summary>Resolves a handle against the offered plans; refuses when the list could not be read completely.</summary>
    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, bool includeArchived, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var list = await GetOfferedPlansAsync(includeArchived, ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (list.Truncated)
            throw new BillingException(503, "The plan catalogue is too large to verify right now; try again later.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;

        var plan = await RequireOfferedPlanAsync(planHandle, includeArchived: false, token);
        if (string.IsNullOrWhiteSpace(caller.Email))
            throw new BillingException(422, "Your account has no email address, so a subscription cannot be created.");

        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: token), null);

        var claimKey = $"subscribe:{caller.Name.ToLowerInvariant()}:{plan.Handle}";
        var reference = Guid.NewGuid().ToString("N");
        await ClaimAsync(claimKey, reference, token);

        try
        {
            // The customer: reuse one that already carries this reference, otherwise create it with the subscription.
            var customerExists = true;
            try
            {
                await Call(() => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = caller.Name }, cancellationToken: token), null);
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                customerExists = false;
            }

            var email = caller.Email.Trim();
            var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
            var body = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                Reference = reference,
                PaymentCollectionMethod = site.Site.RelationshipInvoicingEnabled == true
                    ? CollectionMethod.Remittance
                    : CollectionMethod.Invoice,
                CustomerReference = customerExists ? caller.Name : null,
                CustomerAttributes = customerExists
                    ? null
                    : new CustomerAttributes
                    {
                        FirstName = local,
                        LastName = caller.Name,
                        Email = email,
                        Reference = caller.Name,
                    },
            };

            SubscriptionResponse created;
            try
            {
                created = await Call(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } },
                    NoRetry, token),
                    ex => ex is ApiException<CreateSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                        ? Join(m.Errors) : null,
                    write: true);
            }
            catch (UnknownOutcomeException)
            {
                var found = await FindByReferenceAsync(reference, token);
                if (found is null)
                {
                    await ReleaseClaimAsync(claimKey);
                    throw new BillingException(503, "Maxio did not answer and the subscription was not created; please try again.");
                }
                created = new SubscriptionResponse { Subscription = found };
            }

            var sub = created.Subscription
                ?? throw new BillingException(502, "Maxio answered without a subscription.");
            await CompleteClaimAsync(claimKey, sub.Id);
            _logger.LogInformation("Subscribed {Caller} to {Plan} as subscription {Id}", caller.Name, plan.Handle, sub.Id);
            return await BuildDtoAsync(sub, token);
        }
        catch (BillingException ex) when (ex is not UnknownOutcomeException && ex.StatusCode != 503)
        {
            await ReleaseClaimAsync(claimKey); // Maxio refused: let the shopper try again
            throw;
        }
        catch (BillingException)
        {
            await MarkClaimUnknownAsync(claimKey);
            throw;
        }
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            throw new BillingException(503, "Maxio could not confirm whether the subscription was created.", ex);
        }
    }

    // -------------------------------------------------------- subscription page

    public async Task<SubscriptionDto> GetSubscriptionAsync(string caller, int subscriptionId, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var sub = await ReadOwnedAsync(caller, subscriptionId, cts.Token);
        return await BuildDtoAsync(sub, cts.Token);
    }

    // ------------------------------------------------------ pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string caller, int subscriptionId, CancellationToken ct) =>
        TransitionAsync(caller, subscriptionId, ct,
            precheck: s => IsState(s, SubscriptionState.Canceled) ? "A cancelled subscription cannot be paused."
                : IsState(s, SubscriptionState.OnHold) ? "The subscription is already paused." : null,
            write: (id, t) => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            detail: ex => ex is ApiException<PauseSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                ? Join(m.Errors) : null,
            reached: s => IsState(s, SubscriptionState.OnHold),
            message: "Subscription paused.");

    public Task<SubscriptionDto> ResumeAsync(string caller, int subscriptionId, CancellationToken ct) =>
        TransitionAsync(caller, subscriptionId, ct,
            precheck: s => IsState(s, SubscriptionState.OnHold) ? null : "Only a paused subscription can be resumed.",
            write: (id, t) => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            detail: ex => ex is ApiException<ResumeSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                ? Join(m.Errors) : null,
            reached: s => !IsState(s, SubscriptionState.OnHold),
            message: "Subscription resumed. If the renewal date has passed, the renewal is charged now.");

    public Task<SubscriptionDto> CancelAsync(string caller, int subscriptionId, CancellationToken ct) =>
        TransitionAsync(caller, subscriptionId, ct,
            precheck: s => IsState(s, SubscriptionState.Canceled) ? "The subscription is already cancelled." : null,
            write: (id, t) => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            detail: ex => ex is ApiException<CancelSubscriptionError> a && a.Error.TryGetCancelSubscriptionErrorResponse(out var m)
                ? m.ToString() : null,
            reached: s => IsState(s, SubscriptionState.Canceled),
            message: "Subscription cancelled.");

    public Task<SubscriptionDto> RestartAsync(string caller, int subscriptionId, CancellationToken ct) =>
        TransitionAsync(caller, subscriptionId, ct,
            precheck: s => IsState(s, SubscriptionState.Canceled) ? null : "Only a cancelled subscription can be restarted.",
            write: (id, t) => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
                }, NoRetry, t),
            detail: ex => ex is ApiException<ReactivateSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                ? Join(m.Errors) : null,
            reached: s => !IsState(s, SubscriptionState.Canceled),
            message: "Subscription restarted.");

    /// <summary>
    /// Owned read → state precheck → write → (on unknown outcome) re-read to see whether the intended state was reached.
    /// </summary>
    private async Task<SubscriptionDto> TransitionAsync(string caller, int subscriptionId, CancellationToken ct,
        Func<Subscription, string?> precheck,
        Func<int, CancellationToken, Task<SubscriptionResponse>> write,
        Func<ApiException, string?> detail,
        Func<Subscription, bool> reached,
        string message)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var current = await ReadOwnedAsync(caller, subscriptionId, token);
        var conflict = precheck(current);
        if (conflict is not null) throw new BillingException(409, conflict);

        SubscriptionResponse response;
        try
        {
            response = await Call(() => write(subscriptionId, token), detail, write: true, refusalStatus: 409);
        }
        catch (UnknownOutcomeException)
        {
            var after = await ReadSubscriptionAsync(subscriptionId, token);
            if (!reached(after))
                throw new BillingException(503, "Maxio did not answer; the change was not applied. Please try again.");
            response = new SubscriptionResponse { Subscription = after };
        }

        var sub = response.Subscription ?? throw new BillingException(502, "Maxio answered without a subscription.");
        _logger.LogInformation("Subscription {Id} changed by {Caller}: {Message}", subscriptionId, caller, message);
        return (await BuildDtoAsync(sub, token)) with { Message = message };
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlanAsync(string caller, int subscriptionId, string planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;

        var current = await ReadOwnedAsync(caller, subscriptionId, token);
        var plan = await RequireOfferedPlanAsync(planHandle, includeArchived: false, token);

        if (string.Equals(current.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");
        if (IsState(current, SubscriptionState.PastDue) || IsState(current, SubscriptionState.SoftFailure))
            throw new BillingException(409, "A subscription with a failed payment cannot be switched until it is paid.");

        var migratable = IsState(current, SubscriptionState.Active) || IsState(current, SubscriptionState.Trialing);

        try
        {
            if (migratable)
            {
                try
                {
                    await MigrateAsync(subscriptionId, plan.Handle, preservePeriod: true, token);
                }
                catch (BillingException ex) when (ex.StatusCode == 422 &&
                    ex.Message.Contains("prorat", StringComparison.OrdinalIgnoreCase))
                {
                    await MigrateAsync(subscriptionId, plan.Handle, preservePeriod: false, token);
                }
            }
            else
            {
                // A cancelled (or on-hold / unpaid) subscription cannot be migrated: change its product directly.
                await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false },
                    },
                }, NoRetry, token),
                    ex => ex is ApiException<UpdateSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                        ? Join(m.Errors) : null,
                    write: true, refusalStatus: 409);
            }
        }
        catch (UnknownOutcomeException) { /* settled by the re-read below */ }

        // Whatever the answer said, only what Maxio holds now counts.
        var after = await ReadSubscriptionAsync(subscriptionId, token);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(502, "Maxio did not put the subscription on the requested plan.");

        var warnings = new List<string>();
        if (!string.Equals(current.Product?.ProductFamily?.Handle, after.Product?.ProductFamily?.Handle, StringComparison.Ordinal))
            warnings.Add("Components and coupons are not carried over to a plan in a different brand.");
        if (!migratable)
            warnings.Add("The subscription keeps its current state; restart it to be billed on the new plan.");

        _logger.LogInformation("Subscription {Id} switched to {Plan} by {Caller}", subscriptionId, plan.Handle, caller);
        return (await BuildDtoAsync(after, token)) with
        {
            Message = $"Subscription switched to {plan.Name}.",
            Warnings = warnings.Count == 0 ? null : warnings,
        };
    }

    private Task<SubscriptionResponse> MigrateAsync(int subscriptionId, string handle, bool preservePeriod, CancellationToken ct) =>
        Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
        {
            SubscriptionId = subscriptionId,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
            },
        }, NoRetry, ct),
            ex => ex is ApiException<MigrateSubscriptionProductError> a && a.Error.TryGetErrorListResponseModel(out var m)
                ? Join(m.Errors) : null,
            write: true, refusalStatus: 409);

    // ----------------------------------------------------------------- usage

    public async Task<DailyUsage> GetUsageAsync(string caller, int subscriptionId, DateOnly date, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        await ReadOwnedAsync(caller, subscriptionId, token);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: token), null);

        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1); // the upper bound is inclusive at midnight, so the next day's 00:00 rows are dropped below
        var result = new List<ComponentUsageDto>();
        var truncated = false;

        foreach (var item in components)
        {
            var c = item.Component;
            if (c?.ComponentId is null) continue;
            if (c.Kind is null || !(c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent))
                continue;

            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { truncated = true; break; }
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(c.ComponentId.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: token), null);

                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u), u.Memo));
                }
                if (usages.Count < 200) break;
            }

            result.Add(new ComponentUsageDto(c.ComponentId.Value, c.Name, c.ComponentHandle, c.UnitName,
                entries, entries.Sum(e => e.Quantity)));
        }

        return new DailyUsage(subscriptionId, date, result, truncated);
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0m;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
            return d;
        throw new BillingException(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------ admin: plans

    public async Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, int? brandId, string? brandName, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;

        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice < 0) throw new BillingException(400, "The monthly price cannot be negative.");

        // The brand must be one of the catalog's brands.
        var brands = await _brands.ListAsync(token);
        var brand = brandId is not null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(400, brandId is null && brandName is null
                ? "A brand is required: give brandId or brand."
                : "The brand is not one of the shop's catalog brands.");

        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var cents = (long)Math.Round(monthlyPrice * 100m, 0, MidpointRounding.AwayFromZero);
        var handle = $"{brand.Id}-{slug}";
        var familyHandle = BrandFamilyPrefix + brand.Id;

        var claimKey = $"plan:{brand.Id}:{slug}";
        await ClaimAsync(claimKey, handle, token, "A plan with this name already exists for the brand.");

        try
        {
            // find-or-create the brand's product family
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(),
                cancellationToken: token), null);
            if (!families.Any(f => f.ProductFamily?.Handle == familyHandle))
            {
                try
                {
                    await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                        },
                    }, NoRetry, token),
                        ex => ex is ApiException<CreateProductFamilyError> a && a.Error.TryGetErrorListResponseModel(out var m)
                            ? Join(m.Errors) : null,
                        write: true);
                }
                catch (UnknownOutcomeException)
                {
                    var again = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(),
                        cancellationToken: token), null);
                    if (!again.Any(f => f.ProductFamily?.Handle == familyHandle))
                        throw new BillingException(503, "Maxio did not answer; the plan was not created. Please try again.");
                }
            }

            Product? product;
            try
            {
                var created = await Call(() => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, token),
                    ex => ex is ApiException<CreateProductError> a && a.Error.TryGetErrorListResponseModel(out var m)
                        ? Join(m.Errors) : null,
                    write: true);
                product = created.Product;
            }
            catch (UnknownOutcomeException)
            {
                product = await ReadProductByHandleOrNullAsync(handle, token)
                    ?? throw new BillingException(503, "Maxio did not answer; the plan was not created. Please try again.");
            }

            if (product?.Id is null) throw new BillingException(502, "Maxio answered without a product.");
            await CompleteClaimAsync(claimKey, product.Id);
            _logger.LogInformation("Plan {Handle} created for brand {Brand}", handle, brand.Id);
            return new PlanDto(product.Id.Value, handle, product.Name ?? name.Trim(), product.PriceInCents ?? cents,
                (product.PriceInCents ?? cents) / 100m, null, brand.Id, brand.Brand);
        }
        catch (BillingException ex) when (ex.StatusCode != 503)
        {
            await ReleaseClaimAsync(claimKey);
            throw;
        }
        catch (BillingException)
        {
            await MarkClaimUnknownAsync(claimKey);
            throw;
        }
    }

    private async Task<Product?> ReadProductByHandleOrNullAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: ct)).Product;
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            throw new BillingException(503, "Maxio could not confirm whether the plan was created.", ex);
        }
    }

    // --------------------------------------------------- admin: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;

        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new BillingException(400, "The currency must be a three-letter ISO code.");
        if (price < 0) throw new BillingException(400, "The price cannot be negative.");
        var code = currency.Trim().ToUpperInvariant();

        // The plan must be one of the shop's plans (a product in a brand family).
        var plans = await GetOfferedPlansAsync(includeArchived: true, token);
        if (plans.Plans.All(p => p.PlanId != planId))
            throw new BillingException(plans.Truncated ? 503 : 404, plans.Truncated
                ? "The plan catalogue is too large to verify right now; try again later."
                : "There is no such plan.");

        // The currency must be one the site defines.
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: token), null);
        if (site.Site.NonPrimaryCurrencies is null ||
            !site.Site.NonPrimaryCurrencies.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{code} is not a currency enabled on the billing site.");

        var product = (await Call(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId },
            cancellationToken: token), null)).Product;
        var pricePointId = product?.DefaultProductPricePointId
            ?? throw new BillingException(502, "Maxio returned a plan without a default price point.");

        var claimKey = $"currency:{planId}:{code}";
        await ClaimAsync(claimKey, claimKey, token, "A price for this currency is already being set.");

        try
        {
            var existing = (await ReadPricePointAsync(planId, pricePointId, token)).FirstOrDefault(c =>
                string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

            try
            {
                if (existing?.Id is null)
                {
                    await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = code,
                                        Price = (int)Math.Round(price, 0, MidpointRounding.AwayFromZero),
                                        Role = CurrencyPriceRole.Baseline,
                                    },
                                ],
                            },
                        }, NoRetry, token),
                        ex => ex is ApiException<CreateProductCurrencyPricesError> a && a.Error.TryGetErrorArrayMapResponseModel(out var m)
                            ? m.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
                        write: true);
                }

                var current = (await ReadPricePointAsync(planId, pricePointId, token)).FirstOrDefault(c =>
                    string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (current?.Id is not null && !PriceEquals(current.Price, price))
                {
                    await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price }],
                            },
                        }, NoRetry, token),
                        ex => ex is ApiException<UpdateProductCurrencyPricesError> a && a.Error.TryGetErrorArrayMapResponseModel(out var m)
                            ? m.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
                        write: true);
                }
            }
            catch (UnknownOutcomeException) { /* settled by the read-back below */ }

            var final = (await ReadPricePointAsync(planId, pricePointId, token)).FirstOrDefault(c =>
                string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (final is null || !PriceEquals(final.Price, price))
                throw new BillingException(502, "Maxio does not hold the requested price for that currency.");

            await CompleteClaimAsync(claimKey, planId);
            return new CurrencyPriceDto(planId, code, (decimal)(final.Price ?? 0));
        }
        catch (BillingException ex) when (ex.StatusCode != 503 && ex.StatusCode != 502)
        {
            await ReleaseClaimAsync(claimKey);
            throw;
        }
        catch (BillingException)
        {
            await ReleaseClaimAsync(claimKey); // repeatable: the update path converges on the requested price
            throw;
        }
    }

    private static bool PriceEquals(double? held, decimal wanted) =>
        held is not null && Math.Abs((decimal)held.Value - wanted) < 0.005m;

    private async Task<IReadOnlyList<CurrencyPrice>> ReadPricePointAsync(int productId, int pricePointId, CancellationToken ct)
    {
        var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductId.Int(productId),
            PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct), null);
        return pp.PricePoint.CurrencyPrices ?? [];
    }

    // ------------------------------------------------ admin: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;

        var sub = await ReadSubscriptionAsync(subscriptionId, token);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be in the future.");

        if (!(IsState(sub, SubscriptionState.Active) || IsState(sub, SubscriptionState.Trialing)))
            throw new BillingException(409, "Only an active or trialing subscription is billed again, so its billing date cannot be set.");
        if (sub.CancelAtEndOfPeriod == true)
            throw new BillingException(409, "The subscription is set to cancel at the end of the period.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "The subscription uses calendar billing, so its billing date follows the calendar.");
        var ends = new[] { sub.DelayedCancelAt, sub.ScheduledCancellationAt, sub.ExpiresAt }
            .Where(x => x is not null).Select(x => DateOnly.FromDateTime(x!.Value.ToOffset(offset).DateTime)).ToList();
        if (ends.Any(e => e <= date))
            throw new BillingException(409, "The subscription ends before that date.");

        var noon = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        try
        {
            await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = noon } },
            }, NoRetry, token),
                ex => ex is ApiException<UpdateSubscriptionError> a && a.Error.TryGetErrorListResponseModel(out var m)
                    ? Join(m.Errors) : null,
                write: true, refusalStatus: 409);
        }
        catch (UnknownOutcomeException) { /* settled by the re-read below */ }

        var after = await ReadSubscriptionAsync(subscriptionId, token);
        var held = after.CurrentPeriodEndsAt ?? after.NextAssessmentAt;
        if (held is null || DateOnly.FromDateTime(held.Value.ToOffset(offset).DateTime) != date)
            throw new BillingException(502, "Maxio does not hold the requested billing date.");

        var message = after.PaymentCollectionMethod is not null && after.PaymentCollectionMethod != CollectionMethod.Automatic
            ? "The subscriber is invoiced on that date; the invoice is not charged to a card."
            : null;
        _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", subscriptionId, date);
        return new NextBillingDateDto(subscriptionId, date, message);
    }

    // ------------------------------------------------------------- helpers

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await Call(() => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), null);
            return r.Subscription ?? throw new BillingException(502, "Maxio answered without a subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "There is no such subscription.", ex);
        }
    }

    /// <summary>A shopper only ever reaches subscriptions whose Maxio customer reference is their own user name.</summary>
    private async Task<Subscription> ReadOwnedAsync(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "There is no such subscription.");
        return sub;
    }

    private async Task<SubscriptionDto> BuildDtoAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.Id is null || sub.State is null)
            throw new BillingException(502, "Maxio returned an incomplete subscription.");
        var paid = await IsPaidAsync(sub, ct);
        return new SubscriptionDto(sub.Id.Value, sub.State.Value, paid, sub.BalanceInCents ?? 0,
            sub.Product?.Handle ?? string.Empty, sub.Product?.Name ?? string.Empty,
            sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, sub.CanceledAt);
    }

    /// <summary>
    /// The shopper owes nothing when the state is not a payment-failure state, the balance is not positive
    /// and no open invoice of the subscription has an amount due.
    /// </summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (IsState(sub, SubscriptionState.PastDue) || IsState(sub, SubscriptionState.Unpaid) ||
            IsState(sub, SubscriptionState.SoftFailure))
            return false;
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report the subscription's balance.");
        if (sub.BalanceInCents > 0) return false;

        for (var page = 1; ; page++)
        {
            if (page > MaxInvoicePages)
                throw new BillingException(503, "Too many open invoices to tell whether the subscription is paid.");
            var list = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = 200,
            }, cancellationToken: ct), null);
            foreach (var inv in list.Invoices)
            {
                if (inv.SubscriptionId is not null && inv.SubscriptionId != sub.Id) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (list.Invoices.Count < 200) return true;
        }
    }

    private static bool IsState(Subscription sub, SubscriptionState state) => sub.State is not null && sub.State == state;

    private static string? Join(IReadOnlyList<string>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>
    /// The one catch ladder: every SDK failure becomes a <see cref="BillingException"/> with a caller-safe reason.
    /// A transport failure on a write is an <see cref="UnknownOutcomeException"/> for the call site to settle.
    /// </summary>
    private async Task<T> Call<T>(Func<Task<T>> call, Func<ApiException, string?>? detail,
        bool write = false, int refusalStatus = 422)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                if (write) throw new UnknownOutcomeException(ex);
                throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
            }
            throw Translate(ex.StatusCode, null, refusalStatus, ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex.StatusCode, detail?.Invoke(ex), refusalStatus, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio did not answer");
            if (write) throw new UnknownOutcomeException(ex);
            throw new BillingException(503, "Maxio is not reachable right now; please try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private BillingException Translate(HttpStatusCode status, string? detail, int refusalStatus, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Detail}", code, detail);
        return code switch
        {
            404 => new BillingException(404, detail ?? "Maxio does not know that resource.", inner),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", inner),
            429 => new BillingException(503, "The billing system is busy; please try again.", inner),
            >= 400 and < 500 => new BillingException(refusalStatus,
                detail ?? $"Maxio refused the request (HTTP {code}).", inner),
            _ => new BillingException(502, "The billing system returned an error.", inner),
        };
    }

    // ------------------------------------------------------- operation claims

    /// <summary>
    /// Takes the durable claim for an operation. The primary key refuses a second claim; a stale claim
    /// (a subscription since cancelled, an unfinished request, an unknown outcome) is settled against Maxio
    /// and, when it no longer stands for anything, released and retaken once.
    /// </summary>
    private async Task ClaimAsync(string key, string reference, CancellationToken ct, string? conflictMessage = null)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new MaxioOperationClaim { Key = key, Reference = reference, State = MaxioOperationClaim.InFlight };
            _db.MaxioOperationClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.MaxioOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (existing is not null && !await IsStaleAsync(existing, key.StartsWith("subscribe:"), ct))
                throw new BillingException(409, conflictMessage
                    ?? "You already have a subscription to this plan, or a request for it is in progress.");
            await ReleaseClaimAsync(key);
        }
        throw new BillingException(409, conflictMessage ?? "The request is already in progress.");
    }

    private async Task<bool> IsStaleAsync(MaxioOperationClaim claim, bool isSubscription, CancellationToken ct)
    {
        if (!isSubscription) return claim.State == MaxioOperationClaim.InFlight && DateTime.UtcNow - claim.CreatedAtUtc > StaleInFlight;

        if (claim.State == MaxioOperationClaim.Done && claim.MaxioId is not null)
        {
            try
            {
                var sub = await ReadSubscriptionAsync(claim.MaxioId.Value, ct);
                return IsState(sub, SubscriptionState.Canceled) || IsState(sub, SubscriptionState.Expired);
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { return true; }
        }

        if (claim.State == MaxioOperationClaim.Done) return false;
        if (claim.State == MaxioOperationClaim.InFlight && DateTime.UtcNow - claim.CreatedAtUtc <= StaleInFlight) return false;

        // Unknown, or in flight for too long: Maxio decides what happened.
        var found = await FindByReferenceAsync(claim.Reference, ct);
        if (found is null) return true;
        await CompleteClaimAsync(claim.Key, found.Id);
        return IsState(found, SubscriptionState.Canceled) || IsState(found, SubscriptionState.Expired);
    }

    private async Task CompleteClaimAsync(string key, int? maxioId)
    {
        var claim = await _db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        claim.State = MaxioOperationClaim.Done;
        claim.MaxioId = maxioId;
        await _db.SaveChangesAsync();
    }

    private async Task MarkClaimUnknownAsync(string key)
    {
        var claim = await _db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        claim.State = MaxioOperationClaim.Unknown;
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaimAsync(string key)
    {
        var claim = await _db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        _db.MaxioOperationClaims.Remove(claim);
        await _db.SaveChangesAsync();
    }
}
