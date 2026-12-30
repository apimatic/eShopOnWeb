using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (the system of record).
/// </summary>
public class MaxioBillingService
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private const string BrandFamilyPrefix = "brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly Converge _converge;
    private readonly SingleFlight _singleFlight;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IReadRepository<CatalogBrand> brands, Converge converge, SingleFlight singleFlight,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brands = brands;
        _converge = converge;
        _singleFlight = singleFlight;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct) =>
        Bounded(false, ct, async t =>
        {
            var brands = await _brands.ListAsync(t);
            var products = await OfferedProducts(t);
            return (IReadOnlyList<PlanDto>)products.Select(p => ToPlan(p, brands)).ToList();
        });

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> Subscribe(string? userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();

        return Bounded(true, ct, async t =>
        {
            var user = await CurrentUser(userName);
            var product = await OfferedProduct(handle, t);
            var customer = await EnsureCustomer(user, t);

            var key = $"sub:{user.Id}:{product.Handle}";
            var subscription = await _converge.Once(key,
                find: tt => FindLiveSubscription(customer.Id!.Value, product.Handle!, tt),
                write: async tt =>
                {
                    var site = await Typed<SiteResponse, RawError>(
                        () => _client.Sites.ReadSite(cancellationToken: tt), r => r.ReadAsString());
                    var method = site.Site.RelationshipInvoicingEnabled == true
                        ? CollectionMethod.Remittance
                        : CollectionMethod.Invoice;
                    var created = await Typed<SubscriptionResponse, CreateSubscriptionError>(
                        () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = product.Handle,
                                    CustomerId = customer.Id,
                                    PaymentCollectionMethod = method
                                }
                            }
                        }, cancellationToken: tt),
                        e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                    _logger.LogInformation("Maxio subscription {SubscriptionId} created for user {UserId} on plan {Plan}",
                        created.Subscription?.Id, user.Id, product.Handle);
                    return created.Subscription
                           ?? throw new BillingException(502, "Billing provider returned no subscription.");
                }, t);
            return ToDto(subscription);
        });
    }

    // ---------------------------------------------------------------- read

    public Task<SubscriptionDto> GetSubscription(string? userName, int subscriptionId, CancellationToken ct) =>
        Bounded(false, ct, async t =>
        {
            var user = await CurrentUser(userName);
            return ToDto(await OwnedSubscription(user, subscriptionId, t));
        });

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    public Task<SubscriptionDto> Pause(string? userName, int subscriptionId, CancellationToken ct) =>
        Transition(userName, subscriptionId, "pause", ct, async (sub, t) =>
        {
            if (sub.State == SubscriptionState.OnHold) return sub;
            if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
            await Typed<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(
                    new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t),
                e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
            return await Reread(subscriptionId, t);
        }, s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> Resume(string? userName, int subscriptionId, CancellationToken ct) =>
        Transition(userName, subscriptionId, "resume", ct, async (sub, t) =>
        {
            if (sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, "Only a paused subscription can be resumed.");
            await Typed<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(
                    new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t),
                e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
            return await Reread(subscriptionId, t);
        }, s => s.State != SubscriptionState.OnHold);

    public Task<SubscriptionDto> Cancel(string? userName, int subscriptionId, CancellationToken ct) =>
        Transition(userName, subscriptionId, "cancel", ct, async (sub, t) =>
        {
            if (sub.State == SubscriptionState.Canceled) return sub;
            await Typed<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t),
                e => RawMessage(e));
            return await Reread(subscriptionId, t);
        }, s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> Restart(string? userName, int subscriptionId, CancellationToken ct) =>
        Transition(userName, subscriptionId, "restart", ct, async (sub, t) =>
        {
            if (sub.State != SubscriptionState.Canceled)
                throw new BillingException(409, "Only a cancelled subscription can be restarted.");
            await Typed<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(
                    new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t),
                e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
            return await Reread(subscriptionId, t);
        }, s => s.State != SubscriptionState.Canceled);

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchPlan(string? userName, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var target = planHandle.Trim();

        return Bounded(true, ct, async t =>
        {
            var user = await CurrentUser(userName);
            var sub = await OwnedSubscription(user, subscriptionId, t);
            var product = await OfferedProduct(target, t);
            return ToDto(await _singleFlight.Run($"switch:{subscriptionId}:{product.Handle}", async () =>
            {
                if (sub.Product?.Handle == product.Handle) return sub;
                try
                {
                    if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
                    {
                        await Typed<SubscriptionResponse, MigrateSubscriptionProductError>(
                            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                                new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                                {
                                    SubscriptionId = subscriptionId,
                                    Body = new SubscriptionProductMigrationRequest
                                    {
                                        Migration = new SubscriptionProductMigration
                                        {
                                            ProductHandle = product.Handle,
                                            PreservePeriod = true
                                        }
                                    }
                                }, cancellationToken: t),
                            e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                    }
                    else
                    {
                        await Typed<SubscriptionResponse, UpdateSubscriptionError>(
                            () => _client.Subscriptions.UpdateSubscription(
                                new Req.Subscriptions.UpdateSubscriptionOperationRequest
                                {
                                    SubscriptionId = subscriptionId,
                                    Body = new UpdateSubscriptionRequest
                                    {
                                        Subscription = new UpdateSubscription { ProductHandle = product.Handle }
                                    }
                                }, cancellationToken: t),
                            e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                    }
                }
                catch (BillingException ex) when (ex.StatusCode >= 400)
                {
                    var landed = await Reread(subscriptionId, t);
                    if (landed.Product?.Handle == product.Handle) return landed;
                    throw;
                }

                var after = await Reread(subscriptionId, t);
                if (after.Product?.Handle != product.Handle)
                    throw new BillingException(502, "The billing provider did not move the subscription to the new plan.");
                _logger.LogInformation("Subscription {SubscriptionId} switched to {Plan}", subscriptionId, product.Handle);
                return after;
            }));
        });
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> GetUsage(string? userName, int subscriptionId, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)
            || !DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");

        return Bounded(false, ct, async t =>
        {
            var user = await CurrentUser(userName);
            await OwnedSubscription(user, subscriptionId, t);

            var components = await Typed<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
                () => _client.SubscriptionComponents.ListSubscriptionComponents(
                    new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId },
                    cancellationToken: t), r => r.ReadAsString());

            var metered = components
                .Select(c => c.Component)
                .Where(c => c is { ComponentId: not null, ArchivedAt: null } && c.Kind == ComponentKind.MeteredComponent)
                .ToList();

            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var truncated = false;
            var result = new List<ComponentUsageDto>();

            foreach (var component in metered)
            {
                var rows = new List<UsageRowDto>();
                var pages = 0;
                while (true)
                {
                    if (pages >= MaxPages) { truncated = true; break; }
                    pages++;
                    var pageNo = pages;
                    var page = await Typed<IReadOnlyList<MaxioAdvancedBilling.Models.UsageResponse>, RawError>(
                        () => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = subscriptionId,
                            ComponentId = component!.ComponentId!.Value,
                            SinceDate = since,
                            UntilDate = until,
                            Page = pageNo,
                            PerPage = PerPage
                        }, cancellationToken: t), r => r.ReadAsString());
                    if (page.Count == 0) break;
                    foreach (var u in page.Select(p => p.Usage))
                    {
                        // the usage's own calendar date (in the offset it carries) is the day it belongs to
                        if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                            rows.Add(new UsageRowDto(u.Id, QuantityOf(u), u.Memo, u.CreatedAt));
                    }
                    if (page.Count < PerPage) break;
                }
                result.Add(new ComponentUsageDto(component!.ComponentId!.Value, component.ComponentHandle, component.Name,
                    component.UnitName, rows.Sum(r => r.Quantity ?? 0), rows));
            }

            return new UsageResponse(subscriptionId, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        });
    }

    // ---------------------------------------------------------------- admin: plans

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        var cents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
        if (cents <= 0) throw new BillingException(400, "monthlyPrice must be at least 0.01.");
        var planName = name.Trim();

        return Bounded(true, ct, async t =>
        {
            var brands = await _brands.ListAsync(t);
            var catalogBrand = ResolveBrand(brands, brand.Trim())
                ?? throw new BillingException(422, $"Brand '{brand}' is not one of the shop's catalog brands.");

            var familyHandle = BrandFamilyPrefix + catalogBrand.Id;
            var family = await _converge.Once($"family:{familyHandle}",
                find: tt => FindFamily(familyHandle, tt),
                write: async tt =>
                {
                    var created = await Typed<ProductFamilyResponse, CreateProductFamilyError>(
                        () => _client.ProductFamilies.CreateProductFamily(
                            new Req.ProductFamilies.CreateProductFamilyOperationRequest
                            {
                                Body = new CreateProductFamilyRequest
                                {
                                    ProductFamily = new CreateProductFamily
                                    {
                                        Name = catalogBrand.Brand,
                                        Handle = familyHandle,
                                        Description = $"Plans of the {catalogBrand.Brand} brand"
                                    }
                                }
                            }, cancellationToken: tt),
                        e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                    return created.ProductFamily ?? throw new BillingException(502, "Billing provider returned no product family.");
                }, t);

            var handle = Slug($"{familyHandle}-{planName}");
            var product = await _converge.Once($"plan:{handle}",
                find: async tt =>
                {
                    var existing = await FindProduct(handle, tt);
                    if (existing is null) return null;
                    if (existing.Name != planName || existing.PriceInCents != cents
                        || existing.ProductFamily?.Handle != familyHandle)
                        throw new BillingException(409, $"A different plan with handle '{handle}' already exists.");
                    return existing;
                },
                write: async tt =>
                {
                    var created = await Typed<ProductResponse, CreateProductError>(
                        () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                        {
                            ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = planName,
                                    Handle = handle,
                                    Description = $"{planName} ({catalogBrand.Brand})",
                                    PriceInCents = cents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month
                                }
                            }
                        }, cancellationToken: tt),
                        e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                    _logger.LogInformation("Maxio product {Handle} created", handle);
                    return created.Product;
                }, t);
            return ToPlan(product, brands);
        });
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();
        var wanted = price.Value;

        return Bounded(true, ct, async t =>
        {
            var offered = await OfferedProducts(t);
            var product = offered.FirstOrDefault(p => p.Id == planId)
                ?? throw new BillingException(404, $"Plan {planId} was not found.");
            var site = await Typed<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: t), r => r.ReadAsString());
            if (site.Site.NonPrimaryCurrencies is { } allowed
                && !allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"Currency {code} is not enabled on the billing site.");
            var pricePointId = product.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            var done = await _converge.Once($"cur:{pricePointId}:{code}",
                find: async tt =>
                {
                    var cp = (await ReadPricePoint(product.Id!.Value, pricePointId, tt)).CurrencyPrices?
                        .FirstOrDefault(c => IsBaseline(c, code));
                    return cp is not null && Same(cp.Price, wanted) ? cp : null;
                },
                write: async tt =>
                {
                    var point = await ReadPricePoint(product.Id!.Value, pricePointId, tt);
                    if (point.TrialPriceInCents is > 0 || point.InitialChargeInCents is > 0)
                        throw new BillingException(422, "Plans with a trial or initial charge cannot be priced in another currency here.");
                    var existing = point.CurrencyPrices?.FirstOrDefault(c => IsBaseline(c, code));
                    if (existing is null)
                    {
                        await Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                                new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                                {
                                    ProductPricePointId = pricePointId,
                                    Body = new CreateProductCurrencyPricesRequest
                                    {
                                        CurrencyPrices =
                                        [
                                            new CreateProductCurrencyPrice
                                            {
                                                Currency = code,
                                                Price = (int)Math.Round(wanted, MidpointRounding.AwayFromZero),
                                                Role = CurrencyPriceRole.Baseline
                                            }
                                        ]
                                    }
                                }, cancellationToken: tt),
                            e => e.TryGetErrorArrayMapResponseModel(out _) ? "Billing provider rejected the currency price." : RawMessage(e));
                        existing = (await ReadPricePoint(product.Id!.Value, pricePointId, tt)).CurrencyPrices?
                            .FirstOrDefault(c => IsBaseline(c, code));
                    }
                    if (existing is not null && !Same(existing.Price, wanted))
                    {
                        await Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                                new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                                {
                                    ProductPricePointId = pricePointId,
                                    Body = new UpdateCurrencyPricesRequest
                                    {
                                        CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id!.Value, Price = (double)wanted }]
                                    }
                                }, cancellationToken: tt),
                            e => e.TryGetErrorArrayMapResponseModel(out _) ? "Billing provider rejected the currency price." : RawMessage(e));
                        existing = (await ReadPricePoint(product.Id!.Value, pricePointId, tt)).CurrencyPrices?
                            .FirstOrDefault(c => IsBaseline(c, code));
                    }
                    if (existing is null || !Same(existing.Price, wanted))
                        throw new BillingException(502, "The billing provider did not store the requested currency price.");
                    return existing;
                }, t);
            return new CurrencyPriceDto(planId, code, (decimal)(done.Price ?? 0));
        });
    }

    // ---------------------------------------------------------------- admin: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int subscriptionId, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)
            || !DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date must be in the future.");

        return Bounded(true, ct, async t =>
        {
            return ToDto(await _singleFlight.Run($"nbd:{subscriptionId}:{day:yyyyMMdd}", async () =>
            {
                var sub = await ReadSubscriptionOrNotFound(subscriptionId, t);
                if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
                    throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be given a billing date.");
                var offset = sub.NextAssessmentAt?.Offset ?? sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
                var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
                if (sub.NextAssessmentAt is { } cur && DateOnly.FromDateTime(cur.DateTime) == day) return sub;

                try
                {
                    await Typed<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                        }, cancellationToken: t),
                        e => ListMessage(e.TryGetErrorListResponseModel(out var m) ? m : null, e));
                }
                catch (BillingException ex) when (ex.StatusCode >= 400)
                {
                    var landed = await Reread(subscriptionId, t);
                    if (landed.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == day) return landed;
                    throw;
                }

                var after = await Reread(subscriptionId, t);
                if (after.NextAssessmentAt is not { } next || DateOnly.FromDateTime(next.DateTime) != day)
                    throw new BillingException(502, "The billing provider did not move the next billing date.");
                _logger.LogInformation("Subscription {SubscriptionId} next billing date set to {Date}", subscriptionId, day);
                return after;
            }));
        });
    }

    // ================================================================ internals

    private Task<SubscriptionDto> Transition(string? userName, int subscriptionId, string action, CancellationToken ct,
        Func<Subscription, CancellationToken, Task<Subscription>> act, Func<Subscription, bool> isDone) =>
        Bounded(true, ct, async t =>
        {
            var user = await CurrentUser(userName);
            var sub = await OwnedSubscription(user, subscriptionId, t);
            var result = await _singleFlight.Run($"{action}:{subscriptionId}", async () =>
            {
                try
                {
                    return await act(sub, t);
                }
                catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 503 or 504)
                {
                    // refused or unknown outcome: whatever the provider holds now settles it
                    var landed = await Reread(subscriptionId, t);
                    if (landed.State != sub.State && isDone(landed)) return landed;
                    throw;
                }
            });
            _logger.LogInformation("Subscription {SubscriptionId} {Action} ok for user {UserId}, state {State}",
                subscriptionId, action, user.Id, result.State);
            return ToDto(result);
        });

    private async Task<T> Bounded<T>(bool write, CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        // a write runs on the budget alone: a caller hanging up must not cut a write the provider may be carrying out
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested || write)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
    }

    private async Task<ApplicationUser> CurrentUser(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new BillingException(401, "The signed-in user could not be resolved.");
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken t)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "The signed-in user has no e-mail address, so a billing customer cannot be created.");
        var reference = user.Id;
        return await _converge.Once($"customer:{reference}",
            find: async tt =>
            {
                try
                {
                    return (await Typed<CustomerResponse, RawError>(
                        () => _client.Customers.ReadCustomerByReference(
                            new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: tt),
                        r => r.ReadAsString())).Customer;
                }
                catch (BillingException ex) when (ex.StatusCode == 404)
                {
                    return null;
                }
            },
            write: async tt =>
            {
                var created = await Typed<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = user.UserName ?? user.Email,
                                LastName = user.UserName ?? user.Email,
                                Email = user.Email,
                                Reference = reference
                            }
                        }
                    }, cancellationToken: tt),
                    e => e.TryGetCustomerErrorResponseModel(out var m) ? DescribeJson(m) : RawMessage(e));
                return created.Customer;
            }, t);
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string handle, CancellationToken t)
    {
        var list = await Typed<IReadOnlyList<SubscriptionResponse>, RawError>(
            () => _client.Customers.ListCustomerSubscriptions(
                new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t),
            r => r.ReadAsString());
        return list.Select(s => s.Subscription).FirstOrDefault(s =>
            s?.Product?.Handle == handle
            && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired
            && s.State != SubscriptionState.FailedToCreate);
    }

    private async Task<Subscription> ReadSubscriptionOrNotFound(int subscriptionId, CancellationToken t)
    {
        try
        {
            var response = await Typed<SubscriptionResponse, RawError>(
                () => _client.Subscriptions.ReadSubscription(
                    new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t),
                r => r.ReadAsString());
            return response.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        }
    }

    private Task<Subscription> Reread(int subscriptionId, CancellationToken t) => ReadSubscriptionOrNotFound(subscriptionId, t);

    private async Task<Subscription> OwnedSubscription(ApplicationUser user, int subscriptionId, CancellationToken t)
    {
        var sub = await ReadSubscriptionOrNotFound(subscriptionId, t);
        // a subscription that is not the caller's is indistinguishable from one that does not exist
        if (sub.Customer?.Reference is not { } reference || reference != user.Id)
            throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<IReadOnlyList<Product>> OfferedProducts(CancellationToken t)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "The plan list from the billing provider is incomplete.");
            var pageNo = page;
            var batch = await Typed<IReadOnlyList<ProductResponse>, RawError>(
                () => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = pageNo, PerPage = PerPage },
                    cancellationToken: t), r => r.ReadAsString());
            if (batch.Count == 0) break;
            all.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PerPage) break;
        }
        return all.Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle) && p.Id is not null).ToList();
    }

    private async Task<Product> OfferedProduct(string handle, CancellationToken t) =>
        (await OfferedProducts(t)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
        ?? throw new BillingException(404, $"Plan '{handle}' is not offered.");

    private async Task<Product?> FindProduct(string handle, CancellationToken t)
    {
        try
        {
            return (await Typed<ProductResponse, RawError>(
                () => _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle },
                    cancellationToken: t), r => r.ReadAsString())).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<ProductFamily?> FindFamily(string handle, CancellationToken t)
    {
        var list = await Typed<IReadOnlyList<ProductFamilyResponse>, RawError>(
            () => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(),
                cancellationToken: t), r => r.ReadAsString());
        return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt is null && f.Id is not null);
    }

    private async Task<ProductPricePoint> ReadPricePoint(int productId, int pricePointId, CancellationToken t) =>
        (await Typed<ProductPricePointResponse, RawError>(
            () => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = productId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: t), r => r.ReadAsString())).PricePoint;

    private static bool IsBaseline(CurrencyPrice c, string code) =>
        string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline;

    private static bool Same(double? actual, decimal wanted) => actual is { } a && Math.Abs((decimal)a - wanted) < 0.005m;

    private static CatalogBrand? ResolveBrand(IEnumerable<CatalogBrand> brands, string brand)
    {
        var list = brands.ToList();
        return list.FirstOrDefault(b => string.Equals(b.Brand, brand, StringComparison.OrdinalIgnoreCase))
               ?? (int.TryParse(brand, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                   ? list.FirstOrDefault(b => b.Id == id)
                   : null);
    }

    private static string Slug(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch < 128) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static PlanDto ToPlan(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        int? brandId = null;
        string? brand = p.ProductFamily?.Name;
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle is not null && familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(BrandFamilyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && brands.FirstOrDefault(b => b.Id == id) is { } match)
        {
            brandId = match.Id;
            brand = match.Brand;
        }
        else if (brand is not null && brands.FirstOrDefault(b => string.Equals(b.Brand, brand, StringComparison.OrdinalIgnoreCase)) is { } byName)
        {
            brandId = byName.Id;
        }
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", cents, cents / 100m, p.Interval,
            p.IntervalUnit?.Value, brand, brandId);
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents
                      ?? throw new BillingException(502, "The billing provider did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.Value,
            balance <= 0, balance, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, s.AutomaticallyResumeAt);
    }

    private static decimal? QuantityOf(Usage u)
    {
        if (u.Quantity is null) return null;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s)
            && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ---------------------------------------------------------------- Maxio error boundary

    private static string? ListMessage(ErrorListResponseModel? list, ApiError error) =>
        list is null ? RawMessage(error) : string.Join("; ", list.Errors);

    private static string? RawMessage(ApiError error) => error.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null;

    private static string? DescribeJson(object model) => Trim(System.Text.Json.JsonSerializer.Serialize(model));

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private async Task<T> Typed<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? reason = null;
            try { reason = describe(ex.Error) is { Length: > 0 } d ? Trim(d) : null; } catch (Exception) { /* keep the status */ }
            throw Refusal((int)ex.StatusCode, reason, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response ({Status})", (int)ex.StatusCode);
            var status = (int)ex.StatusCode;
            throw status is >= 400 and < 500 ? Refusal(status, null, ex)
                : new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Refusal((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(500, "Billing is not configured correctly.", ex);
        }
    }

    private BillingException Refusal(int status, string? reason, Exception inner)
    {
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        switch (status)
        {
            case 404:
                return new BillingException(404, reason ?? "Not found at the billing provider.", inner);
            case 401 or 403:
                return new BillingException(500, "Billing is not configured correctly.", inner); // our credentials, not the caller's fault
            case 429:
                return new BillingException(503, "The billing provider is busy, try again shortly.", inner);
            case >= 500:
                return new BillingException(502, "The billing provider failed to process the request.", inner);
            case 409:
                return new BillingException(409, reason ?? "Conflicts with the current billing state.", inner);
            default:
                return new BillingException(422, reason ?? $"The billing provider refused the request (HTTP {status}).", inner);
        }
    }
}
