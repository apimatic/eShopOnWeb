using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All calls to Maxio. Every failure leaves this class as a <see cref="BillingException"/>
/// carrying the HTTP status the endpoint should answer and a caller-safe reason.
/// </summary>
public class MaxioBillingService
{
    // Overall budget for one endpoint call (the SDK's own Timeout is per attempt).
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private const int UsagePageSize = 200;
    private const int MaxUsagePages = 50;
    private const int MaxProductPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Call(async t =>
    {
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: t);
            plans.AddRange(items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle)).Select(p => ToPlan(p!)));
            if (items.Count < 200) break;
        }
        return new ListPlansResponse(plans);
    }, ct);

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct) => Call(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.Price is null || request.Price < 0) throw new BillingException(400, "price must be zero or greater.");
        if (request.Price != decimal.Round(request.Price.Value, 2)) throw new BillingException(400, "price must have at most two decimals.");

        var brand = await ResolveBrandAsync(request, t);
        var familyId = await FindOrCreateFamilyAsync(brand.Brand, t);

        var created = await _client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = request.Name.Trim(),
                    Handle = NewHandle(request.Name),
                    Description = request.Name.Trim(),
                    PriceInCents = (long)decimal.Round(request.Price.Value * 100m, 0),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                },
            },
        }, cancellationToken: t);
        return ToPlan(created.Product);
    }, ct);

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) => Call(async t =>
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency is null || currency.Length != 3 || !currency.All(char.IsLetter)) throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price is null || request.Price < 0) throw new BillingException(400, "price must be zero or greater.");

        var product = (await ReadProductAsync(planId, t)).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

        var existing = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: t)).PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        CurrencyPricesResponse result;
        if (existing?.Id is int existingId)
        {
            result = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)request.Price.Value }],
                },
            }, cancellationToken: t);
        }
        else
        {
            result = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(request.Price.Value), Role = CurrencyPriceRole.Baseline }],
                },
            }, cancellationToken: t);

            // The create call takes whole currency units only; set a fractional price exactly afterwards.
            if (request.Price.Value != decimal.Truncate(request.Price.Value))
            {
                var createdId = result.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id;
                if (createdId is int cid)
                {
                    result = await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = cid, Price = (double)request.Price.Value }] },
                    }, cancellationToken: t);
                }
            }
        }

        var saved = result.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto(planId, currency, (decimal)(saved?.Price ?? (double)request.Price.Value), saved?.FormattedPrice);
    }, ct);

    // -------------------------------------------------------- subscriptions

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Call(async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var product = (await ReadPlanByHandleAsync(planHandle.Trim(), t)).Product;
        if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");

        var customerId = await FindOrCreateCustomerAsync(user, t);

        // No card details: collect by invoice/remittance instead of automatic card charges.
        MaxioSubscription? subscription = null;
        BillingException? firstFailure = null;
        foreach (var method in new[] { CollectionMethod.Remittance, CollectionMethod.Invoice })
        {
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = product.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                        },
                    },
                }, cancellationToken: t);
                subscription = response.Subscription;
                break;
            }
            catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
            {
                firstFailure ??= Translate(ex);
            }
        }
        if (subscription is null) throw firstFailure ?? new BillingException(422, "Maxio could not create the subscription.");
        return ToSubscription(subscription);
    }, ct);

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => Call(async t =>
        ToSubscription(await GetOwnedAsync(user, id, t)), ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Call(async t =>
    {
        var sub = await GetOwnedAsync(user, id, t);
        if (Is(sub, SubscriptionState.OnHold) || Is(sub, SubscriptionState.Paused)) return ToSubscription(sub);
        var r = await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return ToSubscription(r.Subscription);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Call(async t =>
    {
        var sub = await GetOwnedAsync(user, id, t);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return ToSubscription(sub);
        var r = await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return ToSubscription(r.Subscription);
    }, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Call(async t =>
    {
        var sub = await GetOwnedAsync(user, id, t);
        if (Is(sub, SubscriptionState.Canceled)) return ToSubscription(sub);
        var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
        return ToSubscription(r.Subscription);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Call(async t =>
    {
        var sub = await GetOwnedAsync(user, id, t);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return ToSubscription(sub);
        var r = await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t);
        return ToSubscription(r.Subscription);
    }, ct);

    public Task<SubscriptionDto> SwitchPlanAsync(string user, int id, string? planHandle, CancellationToken ct) => Call(async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var product = (await ReadPlanByHandleAsync(planHandle.Trim(), t)).Product;
        if (product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");

        var sub = await GetOwnedAsync(user, id, t);
        if (string.Equals(sub.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase)) return ToSubscription(sub);

        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing))
        {
            var r = await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = product.Handle },
                },
            }, cancellationToken: t);
            return ToSubscription(r.Subscription);
        }

        // Migration is refused outside active/trialing; a plain update changes the product in any state.
        var u = await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription { ProductHandle = product.Handle },
            },
        }, cancellationToken: t);
        // Switching puts the shopper on the new plan: a cancelled subscription is restarted on it.
        if (Is(u.Subscription ?? sub, SubscriptionState.Canceled))
        {
            var restarted = await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t);
            return ToSubscription(restarted.Subscription);
        }
        return ToSubscription(u.Subscription);
    }, ct);

    public Task<DayUsageDto> GetUsageAsync(string user, int id, DateOnly day, CancellationToken ct) => Call(async t =>
    {
        await GetOwnedAsync(user, id, t);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        var truncated = false;

        foreach (var component in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var records = new List<UsageRecordDto>();
            var page = 1;
            for (; page <= MaxUsagePages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = component!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = UsagePageSize,
                }, cancellationToken: t);

                // until_date is inclusive of midnight at the end of the day: keep only usage created on the picked day.
                records.AddRange(usages.Select(u => u.Usage)
                    .Where(u => u != null && u.CreatedAt is { } c && DateOnly.FromDateTime(c.DateTime) == day)
                    .Select(u => new UsageRecordDto(u!.Id, QuantityOf(u), u.CreatedAt, u.Memo)));
                if (usages.Count < UsagePageSize) break;
            }
            if (page > MaxUsagePages) truncated = true;

            result.Add(new ComponentUsageDto(component!.ComponentId!.Value, component.ComponentHandle, component.Name, component.UnitName,
                records.Sum(r => r.Quantity), records));
        }
        return new DayUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }, ct);

    public Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Call(async t =>
    {
        if (!TryParseDate(date, out var when)) throw new BillingException(400, "date must be an ISO date (YYYY-MM-DD) or timestamp.");
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "date must be in the future.");

        var sub = await ReadSubscriptionAsync(id, t);
        if (Is(sub, SubscriptionState.Canceled) || Is(sub, SubscriptionState.OnHold) || Is(sub, SubscriptionState.Paused)
            || Is(sub, SubscriptionState.AwaitingSignup) || Is(sub, SubscriptionState.Expired))
        {
            throw new BillingException(409, $"A {sub.State} subscription is not billed; restart or resume it before setting the next billing date.");
        }

        var u = await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
        }, cancellationToken: t);
        return new NextBillingDateDto(id, u.Subscription?.State?.Value, u.Subscription?.CurrentPeriodEndsAt);
    }, ct);

    // -------------------------------------------------------------- helpers

    // Maxio does not generate product handles, and a plan is subscribed to by handle.
    private static string NewHandle(string name)
    {
        var slug = new string(name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        return $"{(slug.Length == 0 ? "plan" : slug)}-{Guid.NewGuid().ToString("N")[..8]}";
    }

    private static bool Is(MaxioSubscription s, SubscriptionState state) => s.State == state;

    private static bool TryParseDate(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            // Date only: bill at noon UTC on that date.
            value = new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            return true;
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }

    public static bool TryParseDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id, p.Handle, p.Name, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    private static SubscriptionDto ToSubscription(MaxioSubscription? s)
    {
        if (s?.Id is null) throw new BillingException(502, "Billing provider returned an unreadable subscription.");
        // Paid = the shopper owes nothing: no outstanding balance on the subscription.
        var paid = (s.BalanceInCents ?? 0) <= 0;
        return new SubscriptionDto(s.Id.Value, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents, s.CurrentPeriodEndsAt);
    }

    private async Task<MaxioSubscription> ReadSubscriptionAsync(int id, CancellationToken t)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t);
            return r.Subscription ?? throw new BillingException(502, "Billing provider returned an unreadable subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
    }

    private async Task<MaxioSubscription> GetOwnedAsync(string user, int id, CancellationToken t)
    {
        var sub = await ReadSubscriptionAsync(id, t);
        // A subscription that is not the caller's looks the same as one that does not exist.
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<ProductResponse> ReadPlanByHandleAsync(string handle, CancellationToken t)
    {
        try
        {
            return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Plan not found.", ex);
        }
    }

    private async Task<ProductResponse> ReadProductAsync(int id, CancellationToken t)
    {
        try
        {
            return await _client.Products.ReadProduct(new ReadProductRequest { ProductId = id }, cancellationToken: t);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Plan not found.", ex);
        }
    }

    private async Task<int> FindOrCreateCustomerAsync(string user, CancellationToken t)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t);
            if (found.Customer?.Id is int existing) return existing;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // no customer yet: create below
        }

        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = local,
                    LastName = "Shopper",
                    Email = user.Contains('@') ? user : $"{user}@example.com",
                    Reference = user,
                },
            },
        }, cancellationToken: t);
        return created.Customer?.Id ?? throw new BillingException(502, "Billing provider returned an unreadable customer.");
    }

    private async Task<CatalogBrand> ResolveBrandAsync(CreatePlanRequest request, CancellationToken t)
    {
        var brands = await _brands.ListAsync(t);
        CatalogBrand? brand;
        if (request.BrandId is int brandId) brand = brands.FirstOrDefault(b => b.Id == brandId);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
            brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        else throw new BillingException(400, "brand (or brandId) is required.");

        return brand ?? throw new BillingException(422, "brand is not one of the brands in the catalog.");
    }

    private async Task<int> FindOrCreateFamilyAsync(string name, CancellationToken t)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        var match = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.Id != null && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match?.Id is int id) return id;

        var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
        {
            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name } },
        }, cancellationToken: t);
        return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned an unreadable product family.");
    }

    // ------------------------------------------------------ error boundary

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await operation(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            throw new BillingException(502, "Billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(503, "Billing provider did not answer in time; the outcome is unknown, please check and retry.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "Billing provider is unreachable; the outcome is unknown, please check and retry.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(503, "Billing provider did not answer in time; the outcome is unknown, please check and retry.");
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Detail(ex);
        _logger.LogWarning("Maxio answered {Status} for {Method} {Path}: {Detail}", status, ex.Method, ex.RequestUri?.AbsolutePath, detail);

        return status switch
        {
            401 or 403 => new BillingException(502, "Billing provider is unavailable.", ex),
            429 => new BillingException(503, "Billing provider is busy; please retry shortly.", ex),
            404 => new BillingException(404, detail ?? "Not found.", ex),
            >= 400 and < 500 => new BillingException(status, detail ?? "Billing provider rejected the request.", ex),
            _ => new BillingException(502, "Billing provider failed to process the request.", ex),
        };
    }

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MigrateSubscriptionProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var l) ? List(l) : null,
        ApiException<CreateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null),
        ApiException<UpdateProductCurrencyPricesError> e => Map(e.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null),
        _ => null,
    };

    private static string? List(ErrorListResponse1? l) => l is { Errors.Count: > 0 } ? string.Join(" ", l.Errors) : null;

    private static string? Map(ErrorArrayMapResponse1? m) =>
        m?.Errors is { Count: > 0 } d ? string.Join(" ", d.Select(kv => $"{kv.Key}: {kv.Value}")) : null;
}
