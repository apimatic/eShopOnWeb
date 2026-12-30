using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls for the subscription features. Failures surface as <see cref="BillingException"/>
/// carrying the HTTP status the endpoint answers with and a reason.
/// </summary>
public class BillingService
{
    private const string BrandHandlePrefix = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly SubscriptionState[] LiveStates = [SubscriptionState.Active, SubscriptionState.Trialing];

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _converge = converge;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private static BillingException Translate(int status, string? reason, Exception inner)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? $"Maxio refused the request (HTTP {status})." : reason;
        return status switch
        {
            404 => new BillingException(404, reason, inner),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", inner),
            422 => new BillingException(422, reason, inner),
            >= 400 and < 500 => new BillingException(status == 400 ? 400 : 409, reason, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner),
        };
    }

    private async Task<T> Run<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> op)
    {
        // A read stops when the caller hangs up; a write runs on the budget alone so it is never cut
        // after Maxio may have acted (a retry then finds the record).
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await op(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with an unreadable body (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            var reason = Describe(ex);
            _logger.LogWarning("Maxio refused a call: HTTP {Status} {Reason}", (int)ex.StatusCode, reason);
            throw Translate((int)ex.StatusCode, reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applicable");
            throw new BillingException(502, "The billing system is not configured.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static string? RawReason(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
        }
        catch
        {
            return null;
        }
    }

    private static string? RawOf(ApiError e) => e.TryGetRawError(out var raw) ? RawReason(raw) : null;

    private static string ListText(ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static string? DictText(ErrorArrayMapResponseModel m) =>
        m.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? Describe(ApiException ex) => ex switch
    {
        ApiException<RawError> e => RawReason(e.Error),
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponseModel(out var m) ? m.Errors?.ToString() : RawOf(e.Error),
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponseModel(out var m) ? ListText(m) : RawOf(e.Error),
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponseModel(out var m) ? DictText(m) : RawOf(e.Error),
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponseModel(out var m) ? DictText(m) : RawOf(e.Error),
        ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var m)
            ? (m.TryGetErrorListResponseModel(out var l) ? ListText(l) : (m.TryGetSingleErrorResponseModel(out var s) ? s.Error : null))
            : RawOf(e.Error),
        _ => null,
    };

    private Task<T> Read<T>(CancellationToken ct, Func<CancellationToken, Task<T>> op) => Run(false, ct, op);

    private Task<T> Write<T>(CancellationToken ct, Func<CancellationToken, Task<T>> op) => Run(true, ct, op);

    private static bool IsNotFound(ApiException ex) => (int)ex.StatusCode == 404;

    // ------------------------------------------------------------------ plans

    private async Task<(List<Product> Products, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (batch.Count < PageSize)
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p)
    {
        int? brandId = null;
        var handle = p.ProductFamily?.Handle;
        if (handle is not null && handle.StartsWith(BrandHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(handle[BrandHandlePrefix.Length..], out var parsed))
        {
            brandId = parsed;
        }
        return new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents,
            p.PriceInCents is null ? null : p.PriceInCents / 100m,
            p.ProductFamily is null ? null : new BrandDto(brandId, p.ProductFamily.Handle, p.ProductFamily.Name));
    }

    public Task<PlanListResponse> ListPlans(CancellationToken ct) => Read(ct, async c =>
    {
        var (products, truncated) = await OfferedProducts(c);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    });

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "planHandle is required.");
        }
        var (products, truncated) = await OfferedProducts(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }
        if (truncated)
        {
            throw new BillingException(503, "The plan list is too long to validate the plan handle right now.");
        }
        throw new BillingException(404, $"There is no plan with handle '{handle}' on offer.");
    }

    // ------------------------------------------------------------------ subscriptions

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) =>
        state is not null && any.Any(a => a == state);

    private static SubscriptionDto ToDto(Subscription s)
    {
        // "paid": the shopper owes nothing. A balance Maxio does not report is never read as paid.
        var paid = s.BalanceInCents is not null && s.BalanceInCents <= 0;
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents, paid,
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private async Task<Subscription> ReadOwned(int id, string user, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (IsNotFound(ex))
        {
            throw new BillingException(404, $"There is no subscription {id}.");
        }
        if (sub is null || !string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
        {
            // Not yours and not existing look the same.
            throw new BillingException(404, $"There is no subscription {id}.");
        }
        return sub;
    }

    public Task<SubscriptionDto> GetSubscription(int id, string user, CancellationToken ct) =>
        Read(ct, async c => ToDto(await ReadOwned(id, user, c)));

    private async Task<Customer> EnsureCustomer(string user, CancellationToken ct)
    {
        var response = await _converge.Once("customer:" + user,
            async c =>
            {
                try
                {
                    return await _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: c);
                }
                catch (ApiException ex) when (IsNotFound(ex))
                {
                    return null;
                }
            },
            async c =>
            {
                var identity = await _users.FindByNameAsync(user);
                var email = identity?.Email ?? user;
                var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
                if (string.IsNullOrWhiteSpace(local))
                {
                    local = "Shopper";
                }
                return await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "-",
                            Email = email,
                            Reference = user,
                        }
                    }
                }, cancellationToken: c);
            }, ct);
        return response.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) =>
        Write(ct, async c =>
        {
            var plan = await OfferedPlan(planHandle, c);
            var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
            var customer = await EnsureCustomer(user, c);
            var customerId = customer.Id ?? throw new BillingException(502, "The billing system returned a customer without id.");

            var response = await _converge.Once($"subscription:{user}:{plan.Handle}",
                async f =>
                {
                    var existing = await _client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: f);
                    return existing.FirstOrDefault(s =>
                        s.Subscription?.Product?.Handle == plan.Handle
                        && !Is(s.Subscription.State, SubscriptionState.Canceled, SubscriptionState.Expired,
                            SubscriptionState.FailedToCreate));
                },
                async w => await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = site?.RelationshipInvoicingEnabled == true
                                ? CollectionMethod.Remittance
                                : CollectionMethod.Invoice,
                        }
                    }
                }, cancellationToken: w), c);

            var sub = response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            var full = (await _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = sub.Id!.Value }, cancellationToken: c)).Subscription ?? sub;
            return ToDto(full);
        });

    /// <summary>Own the subscription, answer as is when <paramref name="done"/>, else run the write and settle.</summary>
    private Task<SubscriptionDto> Transition(int id, string user, string action, Func<Subscription, bool> done,
        Func<Subscription, string?> refuse, Func<CancellationToken, Task<SubscriptionResponse>> write,
        CancellationToken ct) =>
        Write(ct, async c =>
        {
            await ReadOwned(id, user, c);
            var result = await _converge.Once($"sub:{id}:{action}",
                async f =>
                {
                    var s = await ReadOwned(id, user, f);
                    return done(s) ? new SubscriptionResponse { Subscription = s } : null;
                },
                async w =>
                {
                    var s = await ReadOwned(id, user, w);
                    var why = refuse(s);
                    if (why is not null)
                    {
                        throw new BillingException(409, why);
                    }
                    return await write(w);
                }, c);
            // Re-read so the answer (incl. balance) is what Maxio holds now.
            return ToDto(await ReadOwned(id, user, c));
        });

    public Task<SubscriptionDto> Pause(int id, string user, CancellationToken ct) =>
        Transition(id, user, "pause",
            s => Is(s.State, SubscriptionState.OnHold),
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure)
                ? null : $"A subscription in state '{s.State?.Value}' cannot be paused.",
            c => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            ct);

    public Task<SubscriptionDto> Resume(int id, string user, CancellationToken ct) =>
        Transition(id, user, "resume",
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure),
            s => Is(s.State, SubscriptionState.OnHold) ? null : $"A subscription in state '{s.State?.Value}' cannot be resumed.",
            c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            ct);

    public Task<SubscriptionDto> Cancel(int id, string user, CancellationToken ct) =>
        Transition(id, user, "cancel",
            s => Is(s.State, SubscriptionState.Canceled),
            s => Is(s.State, SubscriptionState.Expired, SubscriptionState.FailedToCreate)
                ? $"A subscription in state '{s.State?.Value}' cannot be cancelled." : null,
            c => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            ct);

    public Task<SubscriptionDto> Restart(int id, string user, CancellationToken ct) =>
        Transition(id, user, "restart",
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing),
            s => Is(s.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded)
                ? null : $"A subscription in state '{s.State?.Value}' cannot be restarted.",
            c => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: c),
            ct);

    public Task<SubscriptionDto> Switch(int id, string user, string? planHandle, CancellationToken ct) =>
        Write(ct, async c =>
        {
            var plan = await OfferedPlan(planHandle, c);
            await ReadOwned(id, user, c);
            await _converge.Once($"sub:{id}:switch:{plan.Handle}",
                async f =>
                {
                    var s = await ReadOwned(id, user, f);
                    return s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
                },
                async w =>
                {
                    var s = await ReadOwned(id, user, w);
                    if (Is(s.State, LiveStates))
                    {
                        return await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: w);
                    }
                    // Not migratable (cancelled, on hold, ...): change the product in place.
                    return await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: w);
                }, c);
            return ToDto(await ReadOwned(id, user, c));
        });

    // ------------------------------------------------------------------ usage

    public Task<UsageDayResponse> UsageForDay(int id, string user, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be a valid calendar date in the form YYYY-MM-DD.");
        }
        return Read(ct, async c =>
        {
            await ReadOwned(id, user, c);
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c);
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            foreach (var comp in components.Select(x => x.Component)
                         .Where(x => x is not null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId is not null))
            {
                decimal total = 0;
                var records = 0;
                for (var page = 1; ; page++)
                {
                    if (page > MaxPages)
                    {
                        truncated = true;
                        break;
                    }
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: c);
                    foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
                    {
                        if (u!.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day)
                        {
                            continue;
                        }
                        records++;
                        total += QuantityOf(u.Quantity);
                    }
                    if (usages.Count < PageSize)
                    {
                        break;
                    }
                }
                entries.Add(new UsageEntryDto(comp!.ComponentId, comp.Name, total, records));
            }
            return new UsageDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
        });
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? q)
    {
        if (q is null)
        {
            return 0;
        }
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        return q.TryGetInt(out var i) ? i : 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BillingException(400, "name is required.");
        }
        if (request.MonthlyPrice is null or <= 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
        {
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most two decimals.");
        }
        if (request.CatalogBrandId is null)
        {
            throw new BillingException(400, "catalogBrandId is required.");
        }
        return Write(ct, async c =>
        {
            var brand = await _brands.GetByIdAsync(request.CatalogBrandId.Value, c);
            if (brand is null)
            {
                throw new BillingException(404, $"There is no brand {request.CatalogBrandId} in the catalog.");
            }
            var familyHandle = BrandHandlePrefix + brand.Id;
            var family = await _converge.Once("family:" + familyHandle,
                async f =>
                {
                    var families = (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: f))
                        .Where(x => x.ProductFamily is { ArchivedAt: null }).ToList();
                    // The family this app created for the brand, else an existing family carrying the brand's name.
                    return families.FirstOrDefault(x => x.ProductFamily!.Handle == familyHandle)
                        ?? families.FirstOrDefault(x => string.Equals(x.ProductFamily!.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
                },
                async w => await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                    },
                }, cancellationToken: w), c);
            var familyId = family.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.");

            var handle = Slug(request.Name!);
            var cents = (long)decimal.Round(request.MonthlyPrice.Value * 100m, 0);
            var product = await _converge.Once("plan:" + handle,
                async f =>
                {
                    try
                    {
                        return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: f);
                    }
                    catch (ApiException ex) when (IsNotFound(ex))
                    {
                        return null;
                    }
                },
                async w => await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name!.Trim(),
                            Description = request.Name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: w), c);
            var p = product.Product ?? throw new BillingException(502, "The billing system returned no product.");
            if (p.ProductFamily?.Id != familyId || p.PriceInCents != cents)
            {
                throw new BillingException(409, $"A plan named '{request.Name}' already exists with a different brand or price.");
            }
            return ToPlan(p);
        });
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
        {
            throw new BillingException(400, "currency is required and must be a three-letter code.");
        }
        if (request.Price is null or <= 0)
        {
            throw new BillingException(400, "price must be greater than zero.");
        }
        var currency = request.Currency.Trim().ToUpperInvariant();
        return Write(ct, async c =>
        {
            var (products, truncated) = await OfferedProducts(c);
            var plan = products.FirstOrDefault(p => p.Id == planId);
            if (plan is null)
            {
                throw truncated
                    ? new BillingException(503, "The plan list is too long to validate the plan right now.")
                    : new BillingException(404, $"There is no plan {planId} on offer.");
            }
            var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
            if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            {
                throw new BillingException(400, $"{currency} is the primary currency of the site; the plan's own price is in it.");
            }
            var enabled = site?.NonPrimaryCurrencies ?? [];
            if (!enabled.Any(x => string.Equals(x, currency, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BillingException(400,
                    $"{currency} is not an enabled currency of the site (enabled: {string.Join(", ", enabled)}).");
            }
            var pricePointId = plan.DefaultProductPricePointId
                ?? throw new BillingException(502, "The plan has no default price point.");

            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: c)).PricePoint;
            var current = pp?.CurrencyPrices?.FirstOrDefault(x =>
                string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase) && x.Role == CurrencyPriceRole.Baseline);

            CurrencyPrice? result = null;
            if (current is null)
            {
                result = (await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices =
                        [
                            new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = (int)decimal.Round(request.Price.Value),
                                Role = CurrencyPriceRole.Baseline,
                            },
                        ],
                    },
                }, cancellationToken: c)).CurrencyPrices
                    .FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }
            if (current is null && decimal.Round(request.Price.Value) != request.Price.Value)
            {
                // Create takes whole units only; set the exact fractional price right after.
                var created = result ?? throw new BillingException(502, "The billing system returned no currency price.");
                result = (await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = created.Id!.Value, Price = (double)request.Price.Value }],
                    },
                }, cancellationToken: c)).CurrencyPrices.FirstOrDefault(x => x.Id == created.Id);
            }
            else if (current is not null)
            {
                result = (await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = current.Id!.Value, Price = (double)request.Price.Value }],
                    },
                }, cancellationToken: c)).CurrencyPrices.FirstOrDefault(x => x.Id == current.Id);
            }
            return new CurrencyPriceDto(planId, currency, result is null ? null : (decimal?)result.Price, result?.FormattedPrice);
        });
    }

    // ------------------------------------------------------------------ staff: next billing date

    public Task<NextBillingDateResponse> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date is required and must be a valid calendar date in the form YYYY-MM-DD.");
        }
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new BillingException(400, "date must be in the future.");
        }
        return Write(ct, async c =>
        {
            try
            {
                await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c);
            }
            catch (ApiException ex) when (IsNotFound(ex))
            {
                throw new BillingException(404, $"There is no subscription {id}.");
            }
            var response = await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription
                    {
                        NextBillingAt = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
                    },
                },
            }, cancellationToken: c);
            return new NextBillingDateResponse(id, response.Subscription?.CurrentPeriodEndsAt, response.Subscription?.State?.Value);
        });
    }
}
