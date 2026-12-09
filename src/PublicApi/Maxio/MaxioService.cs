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
using MaxioAdvancedBilling.Models;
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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>All calls to Maxio (the billing system of record) go through here.</summary>
public class MaxioService
{
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KeepResult = TimeSpan.FromSeconds(15);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly ILogger<MaxioService> _logger;

    public MaxioService(MaxioAdvancedBillingClient client, ClaimStore claims, ILogger<MaxioService> logger)
    {
        _client = client;
        _claims = claims;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    private static MaxioException Refuse(HttpStatusCode status, string reason, Exception inner)
    {
        var code = (int)status;
        if (code is 401 or 403) return new MaxioException(502, "The billing system is unavailable.", inner);
        if (code == 429) return new MaxioException(503, "The billing system is busy, try again shortly.", inner);
        if (code is >= 400 and < 500) return new MaxioException(code, reason, inner);
        return new MaxioException(502, "The billing system failed to process the request.", inner);
    }

    private static string Raw(RawError e)
    {
        var s = e.ReadAsString();
        return string.IsNullOrWhiteSpace(s) ? $"Maxio refused the request (HTTP {(int)e.StatusCode})." : s;
    }

    private static string Describe(ErrorListResponse1? b) =>
        b is null ? "Maxio refused the request." : string.Join("; ", b.Errors);

    private static string DescribeAny(object? b) =>
        b is null ? "Maxio refused the request." : JsonSerializer.Serialize(b);

    private static string RawOf(ApiError e) =>
        e.TryGetRawError(out var raw) ? Raw(raw) : "Maxio refused the request.";

    /// <summary>Turns every SDK failure into a MaxioException; if settle is given, a failure with an unknown outcome is settled first.</summary>
    private async Task<T> Translate<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (MaxioException) { throw; }
        catch (ApiException<RawError> e) { throw Refuse(e.StatusCode, Raw(e.Error), e); }
        catch (ApiException<CreateProductError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<CreateProductFamilyError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<CreateProductCurrencyPricesError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var b) ? DescribeAny(b) : RawOf(e.Error), e); }
        catch (ApiException<UpdateProductCurrencyPricesError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var b) ? DescribeAny(b) : RawOf(e.Error), e); }
        catch (ApiException<CreateCustomerError> e) { throw Refuse(e.StatusCode, e.Error.TryGetCustomerErrorResponse1(out var b) ? DescribeAny(b) : RawOf(e.Error), e); }
        catch (ApiException<CreateSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<FindSubscriptionError> e) { throw Refuse(e.StatusCode, RawOf(e.Error), e); }
        catch (ApiException<UpdateSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<PauseSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<ResumeSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<CancelSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? DescribeAny(b) : RawOf(e.Error), e); }
        catch (ApiException<ReactivateSubscriptionError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ApiException<MigrateSubscriptionProductError> e) { throw Refuse(e.StatusCode, e.Error.TryGetErrorListResponse1(out var b) ? Describe(b) : RawOf(e.Error), e); }
        catch (ResponseDeserializationException e)
        {
            _logger.LogError(e, "Maxio answered with a body the SDK could not read (HTTP {Status})", (int)e.StatusCode);
            throw Refuse((int)e.StatusCode is >= 400 and < 500 ? e.StatusCode : HttpStatusCode.BadGateway,
                "The billing system answered with something unreadable.", e);
        }
        catch (SdkConnectionException e) // includes SdkTimeoutException: a write may have landed
        {
            _logger.LogWarning(e, "Maxio call had no usable answer");
            if (settle is not null)
            {
                T? settled = null;
                try { settled = await settle(); } catch (Exception s) { _logger.LogWarning(s, "Could not settle unknown outcome"); }
                if (settled is not null) return settled;
            }
            throw e is SdkTimeoutException
                ? new MaxioException(504, "The billing system did not answer in time.", e)
                : new MaxioException(502, "The billing system could not be reached.", e);
        }
        catch (AuthSchemeException e)
        {
            _logger.LogError(e, "Maxio credentials are missing or rejected");
            throw new MaxioException(502, "The billing system is unavailable.", e);
        }
    }

    /// <summary>One time budget for a whole endpoint call; everything inside shares the token.</summary>
    private async Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(504, "The billing system did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- helpers

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s is not null && any.Any(a => a.Equals(s));

    private static string StateText(Subscription s) => s.State?.Value ?? "unknown";

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    private async Task<List<T>> Page<T>(Func<int, Task<IReadOnlyList<T>>> fetch, int maxPages, Action<bool>? truncated = null)
    {
        var all = new List<T>();
        for (var page = 1; page <= maxPages; page++)
        {
            var items = await fetch(page);
            all.AddRange(items);
            if (items.Count < PerPage) { truncated?.Invoke(false); return all; }
        }
        truncated?.Invoke(true);
        return all;
    }

    private async Task<(List<Product> Products, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var truncated = false;
        var rows = await Page(
            page => Translate(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct)),
            25, t => truncated = t);
        var products = rows.Select(r => r.Product)
            .Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => p!).ToList();
        return (products, truncated);
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = p.ProductFamily?.Name,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioException(400, "A plan handle is required.");
        var (products, truncated) = await OfferedProducts(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is null)
        {
            if (truncated) throw new MaxioException(503, "The plan list is too long to check right now.");
            throw new MaxioException(422, $"'{handle}' is not a plan you can subscribe to.");
        }
        return plan;
    }

    public static string ShopperRef(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private async Task<Subscription> Existing(int id, CancellationToken ct)
    {
        try
        {
            var r = await Translate(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
            return r.Subscription ?? throw new MaxioException(404, "Subscription not found.");
        }
        catch (MaxioException e) when (e.Status == 404)
        {
            throw new MaxioException(404, "Subscription not found.", e);
        }
    }

    /// <summary>A subscription the caller owns; anyone else's looks like it does not exist.</summary>
    private async Task<Subscription> Owned(int id, string shopper, CancellationToken ct)
    {
        var sub = await Existing(id, ct);
        if (!string.Equals(sub.Customer?.Reference, ShopperRef(shopper), StringComparison.Ordinal))
            throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var dto = new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
        };
        var owed = (sub.BalanceInCents ?? 0) / 100m;
        var owes = Is(sub.State, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure) || owed > 0;
        var basis = "state+balance";
        try
        {
            var truncated = false;
            var invoices = await Page(
                async page => (IReadOnlyList<Invoice>)(await Translate(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct))).Invoices,
                10, t => truncated = t);
            var due = invoices.Sum(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m);
            if (due > 0) { owes = true; owed = Math.Max(owed, due); }
            basis = truncated ? "incomplete" : "state+balance+invoices";
            if (truncated) owes = true; // never report paid on an incomplete read
        }
        catch (MaxioException e) when (e.Status is >= 400 and < 500)
        {
            _logger.LogInformation("Invoices not readable for subscription {Id} ({Status}); paid decided on state and balance", sub.Id, e.Status);
        }
        dto.Paid = !owes;
        dto.PaidBasis = basis;
        dto.BalanceDue = owed;
        return dto;
    }

    // ---------------------------------------------------------------- 1. plans

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Run(ct, async token =>
    {
        var (products, truncated) = await OfferedProducts(token);
        return new PlanListDto { Plans = products.Select(ToPlan).ToList(), Truncated = truncated };
    });

    // ---------------------------------------------------------------- 2. subscribe

    private async Task<int> EnsureCustomer(string shopper, string email, CancellationToken ct)
    {
        var reference = ShopperRef(shopper);
        async Task<int?> Find()
        {
            try
            {
                var c = await Translate(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
                return c.Customer?.Id;
            }
            catch (MaxioException e) when (e.Status == 404) { return null; }
        }

        var id = await Find();
        if (id is not null) return id.Value;

        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var created = await Translate(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference },
                    },
                }, cancellationToken: ct),
                async () => (await Find()) is { } found
                    ? new CustomerResponse { Customer = new Customer { Id = found, Reference = reference } }
                    : null);
            if (created.Customer?.Id is { } cid) return cid;
        }
        catch (MaxioException e) when (e.Status == 422)
        {
            id = await Find(); // the provider already holds this customer: carry on with it
            if (id is not null) return id.Value;
            throw;
        }
        throw new MaxioException(502, "The billing system did not return the customer.");
    }

    public Task<SubscriptionDto> Subscribe(string shopper, string? email, string? planHandle, CancellationToken ct) => Run(ct, async token =>
    {
        var plan = await OfferedPlan(planHandle, token);
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioException(422, "Your account has no email address, which billing requires.");
        var key = $"sub:{ShopperRef(shopper)}:{plan.Handle}";
        return await _claims.RunOnce(key, async () =>
        {
            var customerId = await EnsureCustomer(shopper, email, token);
            var site = (await Translate(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");
            var created = await Translate(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: token),
                async () => await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: token));
            var sub = created.Subscription ?? throw new MaxioException(502, "The billing system did not return the subscription.");
            return await ToDto(sub, token);
        }, KeepResult, token);
    });

    // ---------------------------------------------------------------- 3. read

    public Task<SubscriptionDto> GetSubscription(string shopper, int id, CancellationToken ct) => Run(ct, async token =>
        await ToDto(await Owned(id, shopper, token), token));

    // ---------------------------------------------------------------- 4/5. status changes

    private Task<SubscriptionDto> Transition(string verb, string shopper, int id, CancellationToken ct,
        Func<Subscription, CancellationToken, Task<Subscription?>> act) => Run(ct, async token =>
    {
        await Owned(id, shopper, token);
        return await _claims.RunOnce($"{verb}:{ShopperRef(shopper)}:{id}", async () =>
        {
            var current = await Owned(id, shopper, token); // re-read inside the claim: converge on the real state
            var result = await act(current, token) ?? current;
            return await ToDto(result, token);
        }, TimeSpan.Zero, token);
    });

    /// <summary>Re-reads the subscription; returns it when its state is what the write should have produced.</summary>
    private async Task<SubscriptionResponse?> Observed(int id, Func<Subscription, bool> ok, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription is { } s && ok(s) ? r : null;
    }

    public Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct) =>
        Transition("pause", shopper, id, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.OnHold)) return sub;
            if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new MaxioException(409, $"A subscription in state '{StateText(sub)}' cannot be paused.");
            var r = await Translate(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                () => Observed(id, s => Is(s.State, SubscriptionState.OnHold), token));
            return r.Subscription;
        });

    public Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct) =>
        Transition("resume", shopper, id, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing)) return sub;
            if (!Is(sub.State, SubscriptionState.OnHold))
                throw new MaxioException(409, $"Only a paused subscription can be resumed; this one is '{StateText(sub)}'.");
            return await ResumeCall(id, token);
        });

    private async Task<Subscription?> ResumeCall(int id, CancellationToken token)
    {
        var r = await Translate(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            () => Observed(id, s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing), token));
        return r.Subscription;
    }

    public Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct) =>
        Transition("cancel", shopper, id, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.Canceled)) return sub;
            var r = await Translate(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                () => Observed(id, s => Is(s.State, SubscriptionState.Canceled), token));
            return r.Subscription;
        });

    private async Task<Subscription?> ReactivateCall(int id, CancellationToken token)
    {
        var r = await Translate(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: token),
            () => Observed(id, s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing), token));
        return r.Subscription;
    }

    public Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct) =>
        Transition("restart", shopper, id, ct, async (sub, token) =>
        {
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing)) return sub;
            if (!Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
                throw new MaxioException(409, $"Only a cancelled subscription can be restarted; this one is '{StateText(sub)}'.");
            return await ReactivateCall(id, token);
        });

    // ---------------------------------------------------------------- 6. switch

    public Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct) => Run(ct, async token =>
    {
        var plan = await OfferedPlan(planHandle, token);
        await Owned(id, shopper, token);
        return await _claims.RunOnce($"switch:{ShopperRef(shopper)}:{id}:{plan.Handle}", async () =>
        {
            var sub = await Owned(id, shopper, token);

            if (Is(sub.State, SubscriptionState.OnHold))
            {
                await ResumeCall(id, token);
                sub = await Owned(id, shopper, token);
            }

            var onTarget = string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal);
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                if (!onTarget) await MigrateCall(id, plan.Handle!, token);
            }
            else if (Is(sub.State, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            {
                if (!onTarget)
                {
                    await Translate(
                        () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                        }, cancellationToken: token),
                        () => Observed(id, s => s.Product?.Handle == plan.Handle, token));
                }
                await ReactivateCall(id, token);
            }
            else
            {
                throw new MaxioException(409, $"A subscription in state '{StateText(sub)}' cannot be switched to another plan.");
            }

            var after = await Owned(id, shopper, token);
            if (!Is(after.State, SubscriptionState.Active, SubscriptionState.Trialing) || after.Product?.Handle != plan.Handle)
                throw new MaxioException(502, $"The switch did not end on plan '{plan.Handle}' (subscription is '{StateText(after)}' on '{after.Product?.Handle}').");
            return await ToDto(after, token);
        }, TimeSpan.Zero, token);
    });

    private Task<SubscriptionResponse> MigrateCall(int id, string handle, CancellationToken token) =>
        Translate(
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = false },
                },
            }, cancellationToken: token),
            () => Observed(id, s => s.Product?.Handle == handle, token));

    // ---------------------------------------------------------------- 7. usage

    public Task<UsageDayDto> UsageForDay(string shopper, int id, DateOnly day, CancellationToken ct) => Run(ct, async token =>
    {
        await Owned(id, shopper, token);
        var components = await Translate(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
        var dto = new UsageDayDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // Maxio's since/until filters do not follow the site's clock (a usage recorded 01:23 site time on the 10th is
        // missed by since_date=10th), so ask for the day either side and keep only usage recorded on the picked day below.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId is not null).Select(x => x!))
        {
            if (!(c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)) continue;
            var truncated = false;
            var usages = await Page(
                page => Translate(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: token)),
                25, t => truncated = t);
            if (truncated) dto.Truncated = true;
            foreach (var u in usages.Select(x => x.Usage).Where(x => x is not null))
            {
                // keep only usage recorded on the picked day, by the site's clock (the offset created_at carries).
                var at = u!.CreatedAt;
                if (at is null || DateOnly.FromDateTime(at.Value.DateTime) != day) continue;
                var qty = 0m;
                if (u.Quantity is { } q)
                {
                    if (q.TryGetInt(out var qi)) qty = qi;
                    else if (q.TryGetString(out var qs)) decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out qty);
                }
                dto.Usages.Add(new UsageEntryDto
                {
                    Id = u.Id,
                    ComponentId = c.ComponentId,
                    ComponentName = c.Name,
                    Unit = c.UnitName,
                    Quantity = qty,
                    Memo = u.Memo,
                    RecordedAt = at,
                });
                var name = c.Name ?? c.ComponentId.ToString()!;
                dto.TotalsByComponent[name] = dto.TotalsByComponent.GetValueOrDefault(name) + qty;
            }
        }
        return dto;
    });

    // ---------------------------------------------------------------- 8. new plan

    public Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, string? brand, IReadOnlyCollection<string> catalogBrands, CancellationToken ct) => Run(ct, async token =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "A plan name is required.");
        if (monthlyPrice < 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new MaxioException(400, "The monthly price must not be negative and has at most 2 decimals.");
        var catalogBrand = catalogBrands.FirstOrDefault(b => string.Equals(b, brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null)
            throw new MaxioException(422, $"'{brand}' is not a brand in the catalog. Brands: {string.Join(", ", catalogBrands)}.");
        var planName = name.Trim();

        return await _claims.RunOnce($"plan:{catalogBrand.ToLowerInvariant()}:{planName.ToLowerInvariant()}", async () =>
        {
            async Task<ProductFamily?> FindFamily() =>
                (await Translate(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: token)))
                    .Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f is not null && f.ArchivedAt is null && string.Equals(f.Name, catalogBrand, StringComparison.OrdinalIgnoreCase));

            var family = await FindFamily();
            if (family is null)
            {
                try
                {
                    var created = await Translate(
                        () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand } },
                        }, cancellationToken: token));
                    family = created.ProductFamily;
                }
                catch (MaxioException e) when (e.Status == 422)
                {
                    family = await FindFamily(); // the provider already holds it
                    if (family is null) throw;
                }
            }
            if (family?.Id is null) throw new MaxioException(502, "The billing system did not return the brand.");

            var (existing, _) = await OfferedProducts(token);
            var dup = existing.FirstOrDefault(p => p.ProductFamily?.Id == family.Id && string.Equals(p.Name, planName, StringComparison.OrdinalIgnoreCase));
            if (dup is not null)
                throw new MaxioException(409, $"A plan named '{planName}' already exists for brand '{catalogBrand}' (id {dup.Id}).");

            var handle = Slug($"{catalogBrand} {planName}");
            var product = await Translate(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = planName,
                            Description = planName,
                            PriceInCents = (long)decimal.Round(monthlyPrice * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: token),
                async () => await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token));
            return ToPlan(product.Product);
        }, KeepResult, token);
    });

    // ---------------------------------------------------------------- 9. currency price

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct) => Run(ct, async token =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new MaxioException(400, "A 3-letter currency code is required.");
        if (price < 0) throw new MaxioException(400, "The price must not be negative.");
        var code = currency.Trim().ToUpperInvariant();

        return await _claims.RunOnce($"cprice:{planId}:{code}:{price.ToString(CultureInfo.InvariantCulture)}", async () =>
        {
            ProductResponse product;
            try { product = await Translate(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token)); }
            catch (MaxioException e) when (e.Status == 404) { throw new MaxioException(404, $"Plan {planId} not found.", e); }
            var site = (await Translate(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
            var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
            if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
                throw new MaxioException(422, allowed.Count == 0
                    ? $"This billing site has no additional currencies enabled, so a plan cannot be priced in '{code}'."
                    : $"'{code}' is not a currency this site can price in. Available: {string.Join(", ", allowed)}.");
            var pricePointId = product.Product.DefaultProductPricePointId
                ?? throw new MaxioException(422, "The plan has no default price point to price.");

            async Task<CurrencyPrice?> Current() =>
                ((await Translate(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: token))).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>())
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

            Task<CurrencyPricesResponse> Update(int priceId) =>
                Translate(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = priceId, Price = (double)price } },
                    },
                }, cancellationToken: token));

            var existing = await Current();
            if (existing?.Id is { } existingId)
            {
                await Update(existingId);
            }
            else
            {
                await Translate(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = code, Price = (int)Math.Floor(price), Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, cancellationToken: token));
                // The create call takes a whole number; set the exact amount when it has decimals.
                var made = await Current();
                if (made?.Id is { } madeId && (decimal?)made.Price != price) await Update(madeId);
            }

            var final = await Current();
            if (final?.Price is null || (decimal)final.Price.Value != price)
                throw new MaxioException(502, $"Maxio stored {code} price {final?.Price?.ToString(CultureInfo.InvariantCulture) ?? "none"} instead of {price}.");
            return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = (decimal)final.Price.Value, FormattedPrice = final.FormattedPrice };
        }, KeepResult, token);
    });

    // ---------------------------------------------------------------- 10. next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) => Run(ct, async token =>
        await _claims.RunOnce($"nbd:{id}:{date:yyyy-MM-dd}", async () =>
        {
            var sub = await Existing(id, token);
            if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new MaxioException(409, $"The next billing date of a subscription in state '{StateText(sub)}' cannot be set.");
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (date <= today)
                throw new MaxioException(422, $"The next billing date must be after today ({today:yyyy-MM-dd}).");

            bool Done(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;
            if (Done(sub)) return await ToDto(sub, token);

            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
            await Translate(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: token),
                () => Observed(id, Done, token));
            var after = await Existing(id, token);
            if (!Done(after))
                throw new MaxioException(502, $"Maxio did not move the next billing date to {date:yyyy-MM-dd} (period now ends {after.CurrentPeriodEndsAt:O}).");
            return await ToDto(after, token);
        }, KeepResult, token));
}
