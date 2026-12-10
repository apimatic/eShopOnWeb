using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using CatalogBrand = Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ApiSubscription = MaxioAdvancedBilling.Models.Subscription;
using ApiCustomer = MaxioAdvancedBilling.Models.Customer;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the app reports to the caller as a 4xx/5xx with a reason.</summary>
public class BillingProblem : Exception
{
    public int Status { get; }
    public BillingProblem(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>Maxio-backed subscription billing. Maxio is the system of record; the only local state is in-flight claims.</summary>
public class MaxioBilling
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _http;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBilling> _logger;
    private CancellationTokenSource? _budget;

    public MaxioBilling(MaxioAdvancedBillingClient client, IHttpContextAccessor http, UserManager<ApplicationUser> users,
        MaxioClaimStore claims, IRepository<CatalogBrand> brands, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _http = http;
        _users = users;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private CancellationToken Ct
    {
        get
        {
            // One deadline for the whole request, linked to the caller's own cancellation.
            if (_budget == null)
            {
                _budget = CancellationTokenSource.CreateLinkedTokenSource(_http.HttpContext?.RequestAborted ?? CancellationToken.None);
                _budget.CancelAfter(RequestBudget);
            }
            return _budget.Token;
        }
    }

    private string UserName
    {
        get
        {
            var name = _http.HttpContext?.User.FindFirstValue(ClaimTypes.Name);
            if (string.IsNullOrWhiteSpace(name)) throw new BillingProblem(401, "The token carries no user name.");
            return name;
        }
    }

    /// <summary>Runs a handler and turns every failure into a 4xx/5xx with a reason.</summary>
    public async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingProblem p)
        {
            _logger.LogWarning("Billing request refused: {Status} {Message}", p.Status, p.Message);
            return Problem(p.Status, p.Message);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response ({Status})", (int)ex.StatusCode);
            return Problem(502, "The billing system returned a response that could not be processed.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            return Problem(504, "The billing system did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            return Problem(502, "The billing system is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            return Problem(502, "The billing system rejected this application's credentials.");
        }
        catch (ApiException ex)
        {
            var status = MapStatus(ex.StatusCode);
            _logger.LogWarning("Maxio answered {Status}", (int)ex.StatusCode);
            return Problem(status, status == 404 ? "Not found." : $"The billing system refused the request ({(int)ex.StatusCode}).");
        }
        catch (OperationCanceledException) when (_budget?.IsCancellationRequested == true && _http.HttpContext?.RequestAborted.IsCancellationRequested != true)
        {
            return Problem(504, "The request took too long.");
        }
    }

    public static IResult Problem(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    private static int MapStatus(HttpStatusCode code) => (int)code switch
    {
        404 => 404,
        401 or 403 => 502,       // our credentials are wrong; the caller did nothing wrong
        429 => 503,
        >= 400 and < 500 => (int)code,
        _ => 502,
    };

    /// <summary>Builds a BillingProblem for a Maxio error of a Case-A operation, with the body's reason when it has one.</summary>
    private static BillingProblem FromApi<TError>(ApiException<TError> ex, Func<TError, string?> describe) where TError : ApiError
    {
        var status = MapStatus(ex.StatusCode);
        string? reason = null;
        try { reason = describe(ex.Error); } catch { /* reason is best effort */ }
        reason ??= status == 404 ? "Not found." : $"The billing system refused the request ({(int)ex.StatusCode}).";
        if (status == 502) reason = "The billing system could not process the request.";
        return new BillingProblem(status, reason, ex);
    }

    private static string? Joined(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    /// <summary>
    /// Performs a Maxio write. A lost connection (or an unreadable 2xx) leaves the outcome unknown, so the
    /// write's own state is re-read through <paramref name="verify"/> before anything is reported.
    /// </summary>
    private async Task WriteAsync<TError>(Func<CancellationToken, Task> call, Func<TError, string?> describe, Func<Task<bool>>? verify)
        where TError : ApiError
    {
        try
        {
            await call(Ct);
        }
        catch (ApiException<TError> ex)
        {
            throw FromApi(ex, describe);
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ResponseDeserializationException rd && (int)rd.StatusCode is >= 200 and < 300))
        {
            _logger.LogError(ex, "Maxio write outcome unknown; re-reading");
            bool settled;
            try { settled = verify != null && await verify(); }
            catch (Exception) { settled = false; }
            if (!settled)
                throw new BillingProblem(502, "The billing system did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
        }
    }

    /// <summary>Claim -> call -> release. The second concurrent caller is refused before reaching Maxio.</summary>
    private async Task WithClaimAsync(string key, string busyMessage, Func<Task> work)
    {
        key = key.ToLowerInvariant();
        if (!await _claims.TryClaimAsync(key))
            throw new BillingProblem(409, busyMessage);
        try { await work(); }
        finally { await _claims.ReleaseAsync(key); }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name,
    };

    /// <summary>The single filter for "a plan this shop offers": not archived, no card needed.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> OfferedAsync()
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: Ct);
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.Id != null && !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt == null && p.RequireCreditCard != true));
            if (batch.Count < PageSize) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> FindOfferedAsync(Func<Product, bool> match, string what)
    {
        var (plans, truncated) = await OfferedAsync();
        var found = plans.FirstOrDefault(match);
        if (found != null) return found;
        if (truncated) throw new BillingProblem(503, "The plan catalogue is too large to verify right now.");
        throw new BillingProblem(404, $"{what} is not a plan that can be subscribed to.");
    }

    public async Task<ListPlansResponse> ListPlansAsync()
    {
        var (plans, truncated) = await OfferedAsync();
        return new ListPlansResponse { Plans = plans.Select(ToPlan).ToList(), Truncated = truncated };
    }

    // ---------------------------------------------------------------- customer / ownership

    private async Task<ApiCustomer?> FindCustomerAsync(string reference)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: Ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<ApiCustomer> EnsureCustomerAsync()
    {
        var reference = UserName;
        var existing = await FindCustomerAsync(reference);
        if (existing != null) return existing;

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && reference.Contains('@')) email = reference;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingProblem(422, "The account has no email address, so it cannot be billed.");

        ApiCustomer? created = null;
        var key = ("customer:" + reference).ToLowerInvariant();
        if (!await _claims.TryClaimAsync(key))
        {
            // another request is creating the same customer; wait for it, never create twice
            for (var i = 0; i < 10 && created == null; i++)
            {
                await Task.Delay(500, Ct);
                created = await FindCustomerAsync(reference);
            }
            return created ?? throw new BillingProblem(409, "Your billing account is being created; try again shortly.");
        }
        try
        {
            await WriteAsync<CreateCustomerError>(async ct =>
            {
                created = (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = reference, LastName = "Shopper", Email = email, Reference = reference },
                    },
                }, cancellationToken: ct)).Customer;
            }, _ => "The billing system refused to create the customer.", async () =>
            {
                created = await FindCustomerAsync(reference);
                return created != null;
            });
        }
        finally { await _claims.ReleaseAsync(key); }
        return created ?? throw new BillingProblem(502, "Could not create the billing customer.");
    }

    private async Task<ApiSubscription> ReadAsync(int id)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription
                ?? throw new BillingProblem(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingProblem(404, "Subscription not found.", ex);
        }
    }

    /// <summary>Reads a subscription and checks it belongs to the signed-in user; others get 404.</summary>
    private async Task<ApiSubscription> OwnedAsync(int id)
    {
        var sub = await ReadAsync(id);
        if (!string.Equals(sub.Customer?.Reference, UserName, StringComparison.OrdinalIgnoreCase))
            throw new BillingProblem(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(ApiSubscription s, SubscriptionState state) => s.State == state;

    // ---------------------------------------------------------------- subscription view

    private async Task<(bool Paid, decimal Due)> PaidAsync(ApiSubscription sub)
    {
        if (sub.BalanceInCents == null) throw new BillingProblem(502, "The billing system did not report this subscription's balance.");
        var owed = Math.Max(sub.BalanceInCents.Value, 0) / 100m;
        decimal due = 0;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingProblem(502, "The invoice history is too long to evaluate.");
            var invoices = (await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: Ct)).Invoices;
            foreach (var inv in invoices.Where(i => i.SubscriptionId == null || i.SubscriptionId == sub.Id))
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) due += d;
            if (invoices.Count < PageSize) break;
        }
        due = Math.Max(due, owed);
        return (due <= 0, due);
    }

    private async Task<SubscriptionDto> ViewAsync(ApiSubscription sub)
    {
        var (paid, due) = await PaidAsync(sub);
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.Value,
            PlanId = sub.Product?.Id,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Paid = paid,
            BalanceDue = due,
            NextBillingAt = sub.NextAssessmentAt,
            CancelAtEndOfPeriod = sub.CancelAtEndOfPeriod ?? false,
            CanceledAt = sub.CanceledAt,
        };
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id) => await ViewAsync(await OwnedAsync(id));

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingProblem(400, "planHandle is required.");
        var plan = await FindOfferedAsync(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase), $"'{planHandle}'");
        var customer = await EnsureCustomerAsync();
        var customerId = customer.Id ?? throw new BillingProblem(502, "The billing customer has no id.");

        async Task<List<ApiSubscription>> ListMineAsync() =>
            (await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: Ct))
            .Select(s => s.Subscription).Where(s => s != null).Select(s => s!).ToList();

        static bool Live(ApiSubscription s) => !(Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Expired));
        var before = await ListMineAsync();
        if (before.Any(s => Live(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)))
            throw new BillingProblem(409, "You already have a subscription to this plan.");
        var knownIds = before.Select(s => s.Id).ToHashSet();

        var site = (await _client.Sites.ReadSite(cancellationToken: Ct)).Site;
        // No card is collected, so the subscription must not use automatic collection.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        ApiSubscription? created = null;
        await WithClaimAsync($"subscribe:{UserName}:{plan.Handle}", "A subscription request for this plan is already in progress.", () =>
            WriteAsync<CreateSubscriptionError>(async ct =>
            {
                created = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                }, cancellationToken: ct)).Subscription;
            }, e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, async () =>
            {
                created = (await ListMineAsync()).FirstOrDefault(s => !knownIds.Contains(s.Id) &&
                    string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
                return created != null;
            }));

        _logger.LogInformation("User {User} subscribed to {Plan}", UserName, plan.Handle);
        return await ViewAsync(await ReadAsync(created?.Id ?? throw new BillingProblem(502, "The subscription was not created.")));
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    public async Task<SubscriptionDto> PauseAsync(int id)
    {
        var sub = await OwnedAsync(id);
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw new BillingProblem(409, $"A subscription that is {sub.State?.Value} cannot be paused.");
        await WriteAsync<PauseSubscriptionError>(ct => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, async () => Is(await ReadAsync(id), SubscriptionState.OnHold));
        return await ViewAsync(await ReadAsync(id));
    }

    public async Task<SubscriptionDto> ResumeAsync(int id)
    {
        var sub = await OwnedAsync(id);
        if (!Is(sub, SubscriptionState.OnHold))
            throw new BillingProblem(409, "Only a paused subscription can be resumed.");
        await WriteAsync<ResumeSubscriptionError>(ct => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, async () => !Is(await ReadAsync(id), SubscriptionState.OnHold));
        return await ViewAsync(await ReadAsync(id));
    }

    public async Task<SubscriptionDto> CancelAsync(int id)
    {
        var sub = await OwnedAsync(id);
        if (Is(sub, SubscriptionState.Canceled) || Is(sub, SubscriptionState.Expired))
            throw new BillingProblem(409, "The subscription is already cancelled.");
        await WriteAsync<CancelSubscriptionError>(ct => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var r) && r.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null,
            async () => Is(await ReadAsync(id), SubscriptionState.Canceled));
        return await ViewAsync(await ReadAsync(id));
    }

    private Task ReactivateAsync(int id) =>
        WriteAsync<ReactivateSubscriptionError>(ct => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
        }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null,
            async () => !Is(await ReadAsync(id), SubscriptionState.Canceled));

    public async Task<SubscriptionDto> RestartAsync(int id)
    {
        var sub = await OwnedAsync(id);
        await WithClaimAsync($"restart:{id}", "A restart of this subscription is already in progress.", async () =>
        {
            if (Is(sub, SubscriptionState.Canceled))
            {
                await ReactivateAsync(id);
            }
            else if ((Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) && sub.CancelAtEndOfPeriod == true)
            {
                // a cancellation scheduled for the end of the period: withdraw it
                await WriteAsync<CancelDelayedCancellationError>(ct => _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: ct),
                    _ => null, async () => (await ReadAsync(id)).CancelAtEndOfPeriod != true);
            }
            else
            {
                throw new BillingProblem(409, $"A subscription that is {sub.State?.Value} has nothing to restart.");
            }
        });
        return await ViewAsync(await ReadAsync(id));
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(int id, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingProblem(400, "planHandle is required.");
        var plan = await FindOfferedAsync(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase), $"'{planHandle}'");
        var sub = await OwnedAsync(id);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingProblem(409, "The subscription is already on this plan.");
        var canceled = Is(sub, SubscriptionState.Canceled);
        if (!(canceled || Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw new BillingProblem(409, $"A subscription that is {sub.State?.Value} cannot be switched to another plan.");

        await WithClaimAsync($"switch:{id}", "A plan switch for this subscription is already in progress.", async () =>
        {
            if (canceled)
            {
                await ReactivateAsync(id);
            }
            try
            {
                await WriteAsync<MigrateSubscriptionProductError>(ct => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                    },
                }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null,
                    async () => string.Equals((await ReadAsync(id)).Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            }
            catch (BillingProblem p) when (canceled)
            {
                throw new BillingProblem(p.Status, p.Message + " The subscription was reactivated on its previous plan.", p);
            }
        });
        return await ViewAsync(await ReadAsync(id));
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> UsageAsync(int id, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingProblem(400, "date is required and must look like YYYY-MM-DD.");
        await OwnedAsync(id);

        var components = (await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct))
            .Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // Maxio reads dates at midnight in the site's zone and excludes the until-day, so ask for a wider window
        // and keep the usages whose own (site-zone) calendar date is the requested day.
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        foreach (var c in components)
        {
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: Ct);
                foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null && x.CreatedAt.Value.Date == day.Date))
                    total += QuantityOf(u!.Quantity);
                if (usages.Count < PageSize) { truncated = false; break; }
            }
            response.Components.Add(new UsageComponentDto { ComponentId = c!.ComponentId!.Value, Name = c.Name, UnitName = c.UnitName, Quantity = total, Truncated = truncated });
            response.Partial |= truncated;
        }
        return response;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static readonly Regex NotHandle = new("[^a-z0-9]+", RegexOptions.Compiled);
    private static string Slug(string s) => NotHandle.Replace(s.ToLowerInvariant(), "-").Trim('-');

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 255) throw new BillingProblem(400, "name is required (1-255 characters).");
        if (request.MonthlyPrice is null or <= 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
            throw new BillingProblem(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingProblem(400, "brand is required.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingProblem(400, "name must contain letters or digits.");

        // The brand must be one of the shop's catalog brands; this runs before any Maxio write.
        var brand = (await _brands.ListAsync()).FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingProblem(422, $"'{request.Brand}' is not a brand in the catalog.");

        var (existing, truncated) = await OfferedAsync();
        if (existing.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
            throw new BillingProblem(409, $"A plan with handle '{handle}' already exists.");
        if (truncated) throw new BillingProblem(503, "The plan catalogue is too large to check for duplicates.");

        var familyHandle = Slug(brand.Brand);
        Product? result = null;
        await WithClaimAsync($"plan:{handle}", "A plan with this name is already being created.", async () =>
        {
            var familyId = await EnsureFamilyAsync(brand.Brand, familyHandle);
            async Task<bool> FindAsync()
            {
                result = (await OfferedAsync()).Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
                return result != null;
            }
            await WriteAsync<CreateProductError>(async ct =>
            {
                result = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = (long)decimal.Round(request.MonthlyPrice!.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: ct)).Product;
            }, e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, FindAsync);
        });
        return ToPlan(result ?? throw new BillingProblem(502, "The plan was not created."));
    }

    private async Task<string> EnsureFamilyAsync(string brandName, string handle)
    {
        async Task<string?> FindAsync() =>
            (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null &&
                string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase))?.Id?.ToString(CultureInfo.InvariantCulture);

        var found = await FindAsync();
        if (found != null) return found;

        var key = ("family:" + handle).ToLowerInvariant();
        if (!await _claims.TryClaimAsync(key))
        {
            for (var i = 0; i < 10 && found == null; i++) { await Task.Delay(500, Ct); found = await FindAsync(); }
            return found ?? throw new BillingProblem(409, "The brand is being set up; try again shortly.");
        }
        try
        {
            string? id = null;
            await WriteAsync<CreateProductFamilyError>(async ct =>
            {
                id = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } },
                }, cancellationToken: ct)).ProductFamily?.Id?.ToString(CultureInfo.InvariantCulture);
            }, e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, async () => (id = await FindAsync()) != null);
            return id ?? await FindAsync() ?? throw new BillingProblem(502, "The brand could not be created.");
        }
        finally { await _claims.ReleaseAsync(key); }
    }

    // ---------------------------------------------------------------- staff: currency prices

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency == null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new BillingProblem(400, "currency must be a 3-letter ISO code.");
        if (request.Price is null or <= 0) throw new BillingProblem(400, "price must be greater than zero.");
        var price = request.Price.Value;

        var plan = await FindOfferedAsync(p => p.Id == planId, $"Plan {planId}");
        var site = (await _client.Sites.ReadSite(cancellationToken: Ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingProblem(422, $"{currency} is the site's own currency; its price is the plan price.");
        if (site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingProblem(422, $"{currency} is not a currency enabled on the billing site.");
        var ppId = plan.DefaultProductPricePointId ?? throw new BillingProblem(409, "The plan has no default price point.");

        async Task<ProductPricePoint?> PricePointAsync()
        {
            for (var page = 1; page <= 10; page++)
            {
                var res = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
                {
                    ProductId = ProductIdModel.Int(planId), CurrencyPrices = true, Page = page, PerPage = 100,
                }, cancellationToken: Ct);
                var hit = res.PricePoints.FirstOrDefault(p => p.Id == ppId);
                if (hit != null) return hit;
                if (res.PricePoints.Count < 100) break;
            }
            return null;
        }
        async Task<CurrencyPrice?> CurrentAsync() =>
            (await PricePointAsync())?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var pp = await PricePointAsync() ?? throw new BillingProblem(502, "The plan's default price point could not be read.");
        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        Task SetExactAsync(int currencyPriceId) =>
            WriteAsync<UpdateProductCurrencyPricesError>(ct => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = ppId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] },
            }, cancellationToken: ct), ErrorMap, async () => (await CurrentAsync())?.Price == (double)price);

        await WithClaimAsync($"currency:{ppId}:{currency}", "A price for this currency is already being set.", async () =>
        {
            if (existing?.Id != null)
            {
                await SetExactAsync(existing.Id.Value);
                return;
            }

            // The create request types the price as an int; a fractional price is created rounded and then set exactly.
            await WriteAsync<CreateProductCurrencyPricesError>(ct => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = ppId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }],
                },
            }, cancellationToken: ct), ErrorMapCreate, async () => await CurrentAsync() != null);

            if (price != decimal.Truncate(price))
            {
                var made = await CurrentAsync() ?? throw new BillingProblem(502, "The currency price was not found after creating it.");
                await SetExactAsync(made.Id!.Value);
            }
        });

        var final = await CurrentAsync();
        if (final == null || Math.Abs((decimal)(final.Price ?? 0) - price) > 0.0001m)
            throw new BillingProblem(502, "The billing system did not store the requested currency price.");
        return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = price };
    }

    private static string? ErrorMap(UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var b) ? Flatten(b.Errors) : null;
    private static string? ErrorMapCreate(CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var b) ? Flatten(b.Errors) : null;
    private static string? Flatten(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null;

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingProblem(400, "date is required and must be a real date like YYYY-MM-DD.");
        var sub = await ReadAsync(id);
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing) || Is(sub, SubscriptionState.PastDue) || Is(sub, SubscriptionState.SoftFailure)))
            throw new BillingProblem(409, $"A subscription that is {sub.State?.Value} cannot be billed on a date.");

        // Date-only values mean noon in the site's zone; the site's offset is the one its own timestamps carry.
        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today) throw new BillingProblem(422, "date must be in the future.");
        var target = new DateTimeOffset(day.Date.AddHours(12), offset);

        await WriteAsync<UpdateSubscriptionError>(ct => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
        }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var b) ? Joined(b.Errors) : null, async () => DateApplied(await ReadAsync(id), day));

        var after = await ReadAsync(id);
        if (!DateApplied(after, day))
            throw new BillingProblem(502, "The billing system did not apply the requested billing date.");
        _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", id, date);
        return new NextBillingDateDto { SubscriptionId = id, NextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
    }

    private static bool DateApplied(ApiSubscription s, DateTime day) =>
        (s.NextAssessmentAt?.Date == day.Date) || (s.CurrentPeriodEndsAt?.Date == day.Date);
}
