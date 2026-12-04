using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Every method is bounded by one deadline; every Maxio write
/// takes a claim first, never retries inside the SDK, and settles an ambiguous connection failure by re-reading.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;
    private CancellationToken _ct;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- deadline

    private IDisposable Begin(CancellationToken requestAborted, int seconds = 30)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        _ct = cts.Token;
        return cts;
    }

    // ---------------------------------------------------------------- error translation

    private static string Trim(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "no detail" : (s.Length > 500 ? s[..500] : s);

    private static BillingException Translate(int status, string detail)
    {
        var msg = "Maxio: " + Trim(detail);
        return status switch
        {
            401 or 403 => new BillingException(502, "Billing provider rejected our credentials."),
            429 => new BillingException(503, "Billing provider is busy. Try again shortly."),
            404 => new BillingException(404, msg),
            >= 400 and < 500 => new BillingException(status, msg),
            _ => new BillingException(502, "Billing provider failed to process the request."),
        };
    }

    private sealed class UnknownOutcomeException : BillingException
    {
        public UnknownOutcomeException(Exception inner) : base(502,
            "The outcome of the request is unknown; re-check the resource before trying again.", inner) { }
    }

    private sealed class SettledException<T> : BillingException
    {
        public T Result { get; }
        public SettledException(T result) : base(200, "settled") { Result = result; }
    }

    private async Task<T> Exec<T>(Func<Task<T>> call, Func<ApiException, string?> typedDetail,
        Func<Task<T?>>? reconcile) where T : class
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode < 300)
            {
                if (reconcile is null) throw new BillingException(502, "Billing provider returned an unreadable response.", ex);
                throw await Settle(ex, reconcile);
            }
            throw Translate((int)ex.StatusCode, "the request was rejected");
        }
        catch (ApiException ex)
        {
            var detail = ex is ApiException<RawError> raw ? raw.Error.ReadAsString() : typedDetail(ex);
            _logger.LogWarning("Maxio answered {Status}: {Detail}", (int)ex.StatusCode, Trim(detail));
            throw Translate((int)ex.StatusCode, detail ?? "the request was rejected");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call did not complete");
            if (reconcile is null) throw new BillingException(502, "Billing provider is unreachable.", ex);
            throw await Settle(ex, reconcile);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            throw new BillingException(502, "Billing provider credentials are not usable.", ex);
        }
    }

    // re-read after an ambiguous write: a settled result, or an "unknown outcome" refusal
    private async Task<BillingException> Settle<T>(Exception cause, Func<Task<T?>> reconcile) where T : class
    {
        try
        {
            var found = await reconcile();
            if (found is not null) return new SettledException<T>(found);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not settle an unknown outcome");
        }
        return new UnknownOutcomeException(cause);
    }

    private async Task<T> Read<T>(Func<Task<T>> call) where T : class => await Exec(call, _ => null, null);

    private async Task<T> Write<T>(Func<Task<T>> call, Func<ApiException, string?> typedDetail,
        Func<Task<T?>> reconcile) where T : class
    {
        try
        {
            return await Exec(call, typedDetail, reconcile);
        }
        catch (SettledException<T> s)
        {
            return s.Result;
        }
    }

    private async Task<T> Claimed<T>(string key, Func<Task<T>> body)
    {
        var claim = await _claims.AcquireAsync(key);
        try
        {
            var result = await body();
            await claim.ReleaseAsync();
            return result;
        }
        catch (UnknownOutcomeException)
        {
            throw; // leave the claim to expire: the write may have landed
        }
        catch
        {
            await claim.ReleaseAsync();
            throw;
        }
    }

    private static string? Describe<TErr>(ApiException ex, Func<TErr, IEnumerable<string>?> pick) where TErr : ApiError
    {
        if (ex is not ApiException<TErr> a) return null;
        if (a.Error.TryGetRawError(out var raw)) return raw.ReadAsString();
        var list = pick(a.Error);
        return list is null ? null : string.Join("; ", list);
    }

    // ---------------------------------------------------------------- customers

    private async Task<int?> FindCustomerId(string username)
    {
        try
        {
            var r = await Read(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: _ct));
            return r.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerId(string username)
    {
        var id = await FindCustomerId(username);
        if (id is not null) return id.Value;

        return await Claimed("customer:" + username, async () =>
        {
            var again = await FindCustomerId(username);
            if (again is not null) return again.Value;

            var local = username.Contains('@') ? username[..username.IndexOf('@')] : username;
            var email = username.Contains('@') ? username : username + "@shoppers.invalid";
            var created = await Write(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = email,
                            Reference = username
                        }
                    }
                }, NoRetry, _ct),
                ex => ex is ApiException<CreateCustomerError> a
                    ? (a.Error.TryGetRawError(out var raw) ? raw.ReadAsString()
                        : a.Error.TryGetCustomerErrorResponse1(out var b) ? System.Text.Json.JsonSerializer.Serialize(b) : null)
                    : null,
                async () =>
                {
                    var f = await FindCustomerId(username);
                    return f is null ? null : new CustomerResponse { Customer = new Customer { Id = f } };
                });
            return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
        });
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> AllProducts()
    {
        var list = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var p = page;
            var batch = await Read(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: _ct));
            list.AddRange(batch.Select(x => x.Product).Where(x => x.ArchivedAt is null));
            if (batch.Count < PageSize) return (list, false);
        }
        return (list, true);
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle,
        Name = p.Name,
        Description = p.Description,
        Brand = p.ProductFamily?.Name,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value
    };

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        using var deadline = Begin(ct, 45);
        var (products, truncated) = await AllProducts();
        return new PlanListResponse { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
    }

    private async Task<Product> RequirePlanHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await AllProducts();
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match is not null) return match;
        if (truncated) throw new BillingException(503, "Plan catalog too large to verify the plan.");
        throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s is not null && any.Any(a => s == a);

    private static SubscriptionDto ToDto(Subscription s, bool requirePaid = false)
    {
        bool? paid = s.BalanceInCents is null ? null : s.BalanceInCents <= 0;
        if (requirePaid && paid is null)
            throw new BillingException(502, "Billing provider did not report the balance of this subscription.");
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents,
            Paid = paid,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt
        };
    }

    private async Task<Subscription> ReadSub(int id)
    {
        var r = await Read(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
    }

    private async Task<Subscription> LoadOwned(string username, int id)
    {
        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }

        var customerId = await FindCustomerId(username);
        if (customerId is null
            || !string.Equals(sub.Customer?.Reference, username, StringComparison.Ordinal)
            || sub.Customer?.Id != customerId)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        using var deadline = Begin(ct, 45);
        var plan = await RequirePlanHandle(planHandle);
        var customerId = await EnsureCustomerId(username);

        return await Claimed($"subscribe:{username}:{plan.Handle}", async () =>
        {
            var started = DateTimeOffset.UtcNow.AddMinutes(-1);
            async Task<SubscriptionResponse?> Find(bool recentOnly)
            {
                var subs = await Read(() => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: _ct));
                var hit = subs.Select(x => x.Subscription).FirstOrDefault(s => s is not null
                    && s.Product?.Handle == plan.Handle
                    && !Is(s.State, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate)
                    && (!recentOnly || s.CreatedAt >= started));
                return hit is null ? null : new SubscriptionResponse { Subscription = hit };
            }

            if (await Find(false) is not null)
                throw new BillingException(409, $"You already have a live subscription to '{plan.Handle}'.");

            async Task<SubscriptionResponse> Create(CollectionMethod method) => await Write(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                }, NoRetry, _ct),
                ex => Describe<CreateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                () => Find(true));

            SubscriptionResponse created;
            try
            {
                created = await Create(CollectionMethod.Remittance);
            }
            catch (BillingException ex) when (ex.StatusCode == 422
                && ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
            {
                created = await Create(CollectionMethod.Invoice);
            }
            return ToDto(Unwrap(created));
        });
    }

    public async Task<SubscriptionDto> GetSubscription(string username, int id, CancellationToken ct)
    {
        using var deadline = Begin(ct);
        return ToDto(await LoadOwned(username, id), requirePaid: true);
    }

    private async Task<SubscriptionDto> Mutate(string username, int id, CancellationToken ct, int seconds,
        Func<Subscription, Task<Subscription>> action)
    {
        using var deadline = Begin(ct, seconds);
        var sub = await LoadOwned(username, id);
        return await Claimed("sub:" + id, async () => ToDto(await action(sub)));
    }

    private static Subscription Unwrap(SubscriptionResponse r) =>
        r.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");

    private async Task<SubscriptionResponse?> StateReached(int id, params SubscriptionState[] states)
    {
        var s = await ReadSub(id);
        return Is(s.State, states) ? new SubscriptionResponse { Subscription = s } : null;
    }

    public Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct) =>
        Mutate(username, id, ct, 30, async sub =>
        {
            if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new BillingException(409, $"A subscription that is '{sub.State?.Value}' cannot be paused.");
            return Unwrap(await Write(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, _ct),
                ex => Describe<PauseSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                () => StateReached(id, SubscriptionState.OnHold)));
        });

    public Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct) =>
        Mutate(username, id, ct, 30, async sub =>
        {
            if (!Is(sub.State, SubscriptionState.OnHold))
                throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{sub.State?.Value}'.");
            return Unwrap(await Write(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, _ct),
                ex => Describe<ResumeSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                () => StateReached(id, SubscriptionState.Active, SubscriptionState.Trialing)));
        });

    public Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct) =>
        Mutate(username, id, ct, 30, async sub =>
        {
            if (Is(sub.State, SubscriptionState.Canceled))
                throw new BillingException(409, "The subscription is already cancelled.");
            return Unwrap(await Write(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, _ct),
                ex => ex is ApiException<CancelSubscriptionError> a
                    ? (a.Error.TryGetRawError(out var raw) ? raw.ReadAsString()
                        : a.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                            ? System.Text.Json.JsonSerializer.Serialize(b) : null)
                    : null,
                () => StateReached(id, SubscriptionState.Canceled)));
        });

    private async Task<SubscriptionResponse> Reactivate(int id) => await Write(
        () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
        }, NoRetry, _ct),
        ex => Describe<ReactivateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
        () => StateReached(id, SubscriptionState.Active, SubscriptionState.Trialing));

    public Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct) =>
        Mutate(username, id, ct, 30, async sub =>
        {
            if (!Is(sub.State, SubscriptionState.Canceled))
                throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{sub.State?.Value}'.");
            return Unwrap(await Reactivate(id));
        });

    public Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct) =>
        Mutate(username, id, ct, 45, async sub =>
        {
            var plan = await RequirePlanHandle(planHandle);
            if (sub.Product?.Handle == plan.Handle)
                throw new BillingException(409, "The subscription is already on that plan.");

            async Task<SubscriptionResponse?> OnPlan()
            {
                var s = await ReadSub(id);
                return s.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = s } : null;
            }

            async Task Migrate() => await Write(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, NoRetry, _ct),
                ex => Describe<MigrateSubscriptionProductError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                OnPlan);

            async Task ChangeProduct() => await Write(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, NoRetry, _ct),
                ex => Describe<UpdateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                OnPlan);

            var wasCanceledLike = Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded);
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                await Migrate();
            }
            else if (wasCanceledLike)
            {
                BillingException? refused = null;
                try
                {
                    await ChangeProduct();
                }
                catch (BillingException ex) when (ex.StatusCode == 422 && Is(sub.State, SubscriptionState.Canceled))
                {
                    refused = ex;
                }

                if (refused is null)
                {
                    await Reactivate(id);
                }
                else
                {
                    // the product change on a cancelled subscription was refused: reactivate first, then migrate
                    await Reactivate(id);
                    await Migrate();
                }
            }
            else if (Is(sub.State, SubscriptionState.OnHold))
            {
                await ChangeProduct();
            }
            else
            {
                throw new BillingException(409, $"A subscription that is '{sub.State?.Value}' cannot be switched to another plan.");
            }

            var after = await ReadSub(id);
            if (after.Product?.Handle != plan.Handle
                || (wasCanceledLike && !Is(after.State, SubscriptionState.Active, SubscriptionState.Trialing)))
                throw new BillingException(502,
                    $"The switch did not complete: the subscription is now '{after.State?.Value}' on '{after.Product?.Handle}'.");
            return after;
        });

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponseDto> Usage(string username, int id, DateOnly day, CancellationToken ct)
    {
        using var deadline = Begin(ct, 45);
        await LoadOwned(username, id);

        var comps = await Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: _ct));

        var result = new UsageResponseDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in comps.Select(x => x.Component)
                     .Where(c => c is not null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
        {
            var componentId = c!.ComponentId!.Value;
            var comp = new ComponentUsageDto { ComponentId = componentId, Name = c.Name, UnitName = c.UnitName };
            var page = 1;
            for (; page <= MaxUsagePages; page++)
            {
                var p = page;
                var batch = await Read(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: _ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = u.Quantity is null ? null
                        : u.Quantity.TryGetString(out var qs) ? qs
                        : u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : null;
                    comp.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                }
                if (batch.Count < PageSize) break;
            }
            comp.Truncated = page > MaxUsagePages;
            if (comp.Usages.All(u => decimal.TryParse(u.Quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out var _parsed)))
                comp.Total = comp.Usages.Sum(u => decimal.Parse(u.Quantity!, NumberStyles.Any, CultureInfo.InvariantCulture));
            result.Truncated |= comp.Truncated;
            result.Components.Add(comp);
        }
        return result;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        using var deadline = Begin(ct, 45);
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");

        var catalogBrands = await _brands.ListAsync(_ct);
        var brand = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(req.Brand, out var bid) ? catalogBrands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand is null)
            throw new BillingException(400,
                $"'{req.Brand}' is not a catalog brand. Valid brands: {string.Join(", ", catalogBrands.Select(b => b.Brand))}.");
        var name = req.Name.Trim();
        var cents = (long)(req.MonthlyPrice.Value * 100m);

        async Task<ProductFamily?> FindFamily()
        {
            var fams = await Read(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: _ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null
                && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
        }

        var family = await FindFamily();
        if (family is null)
        {
            family = await Claimed("family:" + brand.Brand.ToLowerInvariant(), async () =>
            {
                var existing = await FindFamily();
                if (existing is not null) return existing;
                var created = await Write(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                    }, NoRetry, _ct),
                    ex => Describe<CreateProductFamilyError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                    async () =>
                    {
                        var f = await FindFamily();
                        return f is null ? null : new ProductFamilyResponse { ProductFamily = f };
                    });
                return created.ProductFamily ?? throw new BillingException(502, "Billing provider returned no product family.");
            });
        }
        var familyId = family.Id ?? throw new BillingException(502, "Billing provider returned a family without an id.");

        async Task<Product?> FindPlan()
        {
            var (all, _) = await AllProducts();
            return all.FirstOrDefault(p => p.ProductFamily?.Id == familyId
                && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (await FindPlan() is not null)
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}'.");

        return await Claimed($"plan:{brand.Brand.ToLowerInvariant()}:{name.ToLowerInvariant()}", async () =>
        {
            var created = await Write(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = string.IsNullOrWhiteSpace(req.Description) ? name : req.Description,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, NoRetry, _ct),
                ex => Describe<CreateProductError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                async () =>
                {
                    var p = await FindPlan();
                    return p is null ? null : new ProductResponse { Product = p };
                });
            return ToPlan(await FindPlan() ?? created.Product);
        });
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        using var deadline = Begin(ct, 45);
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
            throw new BillingException(400, "currency must be a 3-letter currency code.");
        if (req.Price is null || req.Price < 0)
            throw new BillingException(400, "price is required and must not be negative.");
        var amount = req.Price.Value;

        var (products, truncated) = await AllProducts();
        var plan = products.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
        {
            if (truncated) throw new BillingException(503, "Plan catalog too large to verify the plan.");
            throw new BillingException(404, $"Plan {planId} not found.");
        }
        if ((plan.TrialPriceInCents ?? 0) > 0 || (plan.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "Plans with a trial price or an initial charge are not supported here.");
        var ppId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<ProductPricePoint> ReadPoint() => (await Read(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(ppId),
                CurrencyPrices = true
            }, cancellationToken: _ct))).PricePoint;

        var point = await ReadPoint();
        if (point.Type == PricePointType.Custom)
            throw new BillingException(409, "Currency prices cannot be added to a custom price point.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "Price points with a trial price or an initial charge are not supported here.");
        CurrencyPrice? Existing(ProductPricePoint p) => p.CurrencyPrices?.FirstOrDefault(c => c.Currency == currency);
        if (Existing(point) is not null)
            throw new BillingException(409, $"The plan already has a {currency} price.");

        var wire = ToWirePrice(amount);
        return await Claimed($"currency:{planId}:{currency}", async () =>
        {
            var created = await Write(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = currency, Price = wire, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, NoRetry, _ct),
                ex => ex is ApiException<CreateProductCurrencyPricesError> a
                    ? (a.Error.TryGetRawError(out var raw) ? raw.ReadAsString()
                        : a.Error.TryGetErrorArrayMapResponse1(out var b) ? FlattenErrors(b) : null)
                    : null,
                async () =>
                {
                    var c = Existing(await ReadPoint());
                    return c is null ? null : new CurrencyPricesResponse { CurrencyPrices = new[] { c } };
                });
            var row = created.CurrencyPrices?.FirstOrDefault(c => c.Currency == currency);
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, FormattedPrice = row?.FormattedPrice, Price = row?.Price };
        });
    }

    private static string FlattenErrors(ErrorArrayMapResponse1 body) =>
        body.Errors is null ? "the request was rejected"
            : string.Join("; ", body.Errors.Select(kv => kv.Key + ": " + string.Join(", ",
                kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? kv.Value.EnumerateArray().Select(v => v.ToString()).Distinct()
                    : new[] { kv.Value.ToString() })));

    // the unit of CreateProductCurrencyPrice.Price is settled against the sandbox (see plan, assumption 6)
    private static int ToWirePrice(decimal amount)
    {
        if (decimal.Round(amount, 0) != amount)
            throw new BillingException(400, "price must be a whole amount of the currency.");
        return (int)amount;
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        using var deadline = Begin(ct, 30);
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "The next billing date must be in the future.");

        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is '{sub.State?.Value}' is not billed again, so it has no next billing date to set.");

        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.UtcDateTime) == date;

        return await Claimed("sub:" + id, async () =>
        {
            await Write(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, _ct),
                ex => Describe<UpdateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? b.Errors : null),
                async () =>
                {
                    var s = await ReadSub(id);
                    return Matches(s) ? new SubscriptionResponse { Subscription = s } : null;
                });
            var after = await ReadSub(id);
            if (!Matches(after))
                throw new BillingException(502,
                    $"Billing provider did not apply the date; the subscription's period now ends {after.CurrentPeriodEndsAt:O}.");
            return ToDto(after);
        });
    }
}
