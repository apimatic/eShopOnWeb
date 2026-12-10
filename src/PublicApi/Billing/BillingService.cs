using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;
using SdkSubscriptionResponse = MaxioAdvancedBilling.Models.SubscriptionResponse;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). Shoppers are identified to Maxio by a customer
/// whose reference is the JWT user name; a subscription belongs to the caller iff its customer reference matches.
/// </summary>
public partial class BillingService
{
    private const string BrandFamilyPrefix = "catalog-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan LockMaxAge = TimeSpan.FromMinutes(2);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ClaimStore claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Bounded(async ct =>
    {
        var (products, truncated) = await ListOfferedAsync(ct);
        var response = new ListPlansResponse { Truncated = truncated };
        response.Plans.AddRange(products.Select(ToPlan));
        return response;
    }, ct);

    // ------------------------------------------------------------ subscribe

    public Task<SubscriptionPageResponse> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Bounded(async ct =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        planHandle = planHandle.Trim();
        await RequireOfferedAsync(planHandle, ct);

        var token = Guid.NewGuid().ToString("N");
        var claimKey = $"subscribe:{user}:{planHandle}";
        if (!await _claims.TryClaimAsync(claimKey, user, token, ct))
            throw BillingException.Conflict("You already have, or are setting up, a subscription to this plan. Restart it instead.");

        var customerKey = $"customer:{user}";
        var customerClaimed = false;
        var succeeded = false;
        try
        {
            var site = await Invoke(c => _client.Sites.ReadSite(cancellationToken: c), null, null, ct);
            // No card details: collection is by remittance (relationship invoicing) or invoice, never automatic.
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var body = new CreateSubscription
            {
                ProductHandle = planHandle,
                PaymentCollectionMethod = method,
                Reference = token,
            };
            if (await FindCustomerAsync(user, ct))
            {
                body = body with { CustomerReference = user };
            }
            else
            {
                if (!await _claims.TryLockAsync(customerKey, user, LockMaxAge, ct))
                    throw BillingException.Conflict("Subscription setup is already in progress for this user.");
                customerClaimed = true;
                var identity = await _users.FindByNameAsync(user);
                var email = identity?.Email;
                if (string.IsNullOrWhiteSpace(email))
                    throw new BillingException(422, "Your account has no email address, so a billing customer cannot be created.");
                body = body with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        FirstName = email.Split('@')[0],
                        LastName = user,
                        Email = email,
                        Reference = user,
                    }
                };
            }

            var created = await Invoke(c => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = body } }, NoRetry, c),
                DescribeErrorList<CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                c => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = token }, cancellationToken: c)!, ct);

            succeeded = true;
            var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            return await BuildPageAsync(sub, ct);
        }
        finally
        {
            if (customerClaimed) await _claims.ReleaseAsync(customerKey, CancellationToken.None);
            if (!succeeded) await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, ct);

    // ------------------------------------------------------- subscription page

    public Task<SubscriptionPageResponse> GetSubscriptionAsync(string user, int subscriptionId, CancellationToken ct) => Bounded(async ct =>
    {
        var sub = await ReadOwnedAsync(user, subscriptionId, ct);
        return await BuildPageAsync(sub, ct);
    }, ct);

    // ----------------------------------------------------- pause / resume / ...

    private Func<CancellationToken, Task<SdkSubscriptionResponse?>> Reread(int id, Func<SdkSubscription?, bool> landed) => async c =>
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c);
        return landed(r.Subscription) ? r : null;
    };

    public Task<SubscriptionPageResponse> PauseAsync(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, s => State(s) switch
        {
            "on_hold" => "The subscription is already paused.",
            "active" or "trialing" or "past_due" or "soft_failure" or "unpaid" => null,
            _ => $"A subscription that is {State(s)} cannot be paused."
        }, c => Invoke(cc => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, cc),
            DescribeErrorList<PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
            Reread(id, s => State(s) == "on_hold"), c));

    public Task<SubscriptionPageResponse> ResumeAsync(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, s => State(s) == "on_hold" ? null : "Only a paused subscription can be resumed.",
            c => Invoke(cc => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, cc),
                DescribeErrorList<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                Reread(id, s => State(s) is "active" or "trialing"), c));

    public Task<SubscriptionPageResponse> CancelAsync(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, s => State(s) == "canceled" ? "The subscription is already cancelled." : null,
            c => Invoke(cc => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, cc),
                DescribeCancelError,
                Reread(id, s => State(s) == "canceled"), c));

    public Task<SubscriptionPageResponse> RestartAsync(string user, int id, CancellationToken ct) =>
        Transition(user, id, ct, s => State(s) == "canceled" ? null : "Only a cancelled subscription can be restarted.",
            c => Invoke(cc => _client.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                    }, NoRetry, cc),
                DescribeErrorList<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                Reread(id, s => State(s) is "active" or "trialing"), c));

    public Task<SubscriptionPageResponse> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        var handle = planHandle.Trim();
        return Transition(user, id, ct, s => s.Product?.Handle == handle ? "The subscription is already on this plan." : null,
            c => Invoke(cc => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, NoRetry, cc),
                DescribeErrorList<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var v) ? v.Errors : null),
                Reread(id, s => s?.Product?.Handle == handle), c),
            beforeWrite: c => RequireOfferedAsync(handle, c));
    }

    /// <summary>Own-check, lock, state check, write, answer with the fresh subscription.</summary>
    private Task<SubscriptionPageResponse> Transition(string user, int id, CancellationToken ct,
        Func<SdkSubscription, string?> refuse,
        Func<CancellationToken, Task<SdkSubscriptionResponse>> write,
        Func<CancellationToken, Task>? beforeWrite = null) => Bounded(async ct =>
    {
        await ReadOwnedAsync(user, id, ct);
        if (beforeWrite != null) await beforeWrite(ct);
        var key = $"sub:{id}";
        if (!await _claims.TryLockAsync(key, user, LockMaxAge, ct))
            throw BillingException.Conflict("Another change to this subscription is in progress.");
        try
        {
            // state is read under the lock so the check and the write see the same subscription
            var current = await ReadOwnedAsync(user, id, ct);
            var reason = refuse(current);
            if (reason != null) throw BillingException.Conflict(reason);
            await write(ct);
            var fresh = await ReadOwnedAsync(user, id, ct);
            return await BuildPageAsync(fresh, ct);
        }
        finally
        {
            await _claims.ReleaseAsync(key, CancellationToken.None);
        }
    }, ct);

    // -------------------------------------------------------------- helpers

    private async Task<(List<Product> Items, bool Truncated)> ListOfferedAsync(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; ; page++)
        {
            var p = page;
            var batch = await Invoke(c => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: c), null, null, ct);
            items.AddRange(batch.Select(b => b.Product).Where(x => x != null && x.ArchivedAt == null));
            if (batch.Count < PerPage) return (items, false);
            if (page >= MaxPages) return (items, true);
        }
    }

    private async Task RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var (items, truncated) = await ListOfferedAsync(ct);
        if (items.Any(p => p.Handle == handle)) return;
        if (truncated) throw new BillingException(502, "The plan catalog is too large to verify this plan.");
        throw BillingException.NotFound($"There is no plan '{handle}' to subscribe to.");
    }

    private async Task<bool> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            return true;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (SdkException ex)
        {
            throw Map(ex, null);
        }
    }

    private async Task<SdkSubscription> ReadAnyAsync(int id, CancellationToken ct)
    {
        var r = await Invoke(c => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), null, null, ct);
        return r.Subscription ?? throw BillingException.NotFound($"There is no subscription {id}.");
    }

    private async Task<SdkSubscription> ReadOwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = await ReadAnyAsync(id, ct);
        // not yours and not existing look the same
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw BillingException.NotFound($"There is no subscription {id}.");
        return sub;
    }

    private async Task<SubscriptionPageResponse> BuildPageAsync(SdkSubscription sub, CancellationToken ct)
    {
        var id = sub.Id ?? throw new BillingException(502, "Maxio returned a subscription without an id.");
        var dto = new SubscriptionDto
        {
            Id = id,
            State = State(sub),
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            NextBillingAt = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
        };

        // paid: the shopper owes nothing. Money still owed = balance, any open invoice, or a dunning state.
        decimal owed = 0;
        for (var page = 1; ; page++)
        {
            var p = page;
            var res = await Invoke(c => _client.Invoices.ListInvoices(new ListInvoicesRequest
                { SubscriptionId = id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage }, cancellationToken: c), null, null, ct);
            foreach (var inv in res.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due)) owed += due;
                else throw new BillingException(502, "Maxio returned an invoice amount this service cannot read.");
            }
            if (res.Invoices.Count < PerPage) break;
            if (page >= MaxPages) throw new BillingException(502, "Too many open invoices to work out whether the subscription is paid.");
        }

        if (sub.BalanceInCents is not long balance)
            throw new BillingException(502, "Maxio returned no balance for the subscription.");
        var dunning = State(sub) is "past_due" or "unpaid" or "soft_failure";
        dto.BalanceDue = Math.Max(Math.Max(balance / 100m, 0m), owed);
        dto.Paid = !dunning && balance <= 0 && owed <= 0;
        return new SubscriptionPageResponse { Subscription = dto };
    }

    private static string State(SdkSubscription? s) => s?.State?.Value ?? string.Empty;

    private static TimeSpan SiteOffset(SdkSubscription sub) =>
        (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Description = p.Description,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name
    };

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ---------------------------------------------------- error translation

    private static Func<Exception, string?> DescribeErrorList<TError>(Func<TError, IReadOnlyList<string>?> pick) where TError : ApiError =>
        ex => ex is ApiException<TError> a && pick(a.Error) is { Count: > 0 } errors ? string.Join("; ", errors) : null;

    /// <summary>
    /// The one place a Maxio failure becomes an app answer. On a write whose connection failed, the write's outcome
    /// is settled by re-reading before answering.
    /// </summary>
    private async Task<T> Invoke<T>(Func<CancellationToken, Task<T>> op, Func<Exception, string?>? describe,
        Func<CancellationToken, Task<T?>>? reconcile, CancellationToken ct) where T : class
    {
        try
        {
            return await op(ct);
        }
        catch (SdkException ex)
        {
            if (reconcile != null && ex is SdkConnectionException)
            {
                try
                {
                    var settled = await reconcile(ct);
                    if (settled != null) return settled;
                }
                catch (SdkException)
                {
                    // could not settle either
                }
                throw new BillingException(502, "The outcome of the change is unknown: Maxio did not answer. Check the subscription before retrying.", ex);
            }
            throw Map(ex, describe);
        }
    }

    private BillingException Map(SdkException ex, Func<Exception, string?>? describe)
    {
        _logger.LogWarning("Maxio call failed: {Kind} {Message}", ex.GetType().Name, ex.Message);
        switch (ex)
        {
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return new BillingException(502, "Maxio answered with a response this service could not read; the outcome is unknown.", ex);
                var reason = describe?.Invoke(ex)
                    ?? (ex is ApiException<RawError> raw ? Trim(raw.Error.ReadAsString()) : null)
                    ?? $"Maxio answered {status}.";
                return status switch
                {
                    401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
                    429 => new BillingException(503, "The billing provider is busy; try again shortly. " + reason, ex),
                    >= 400 and < 500 => new BillingException(status, reason, ex),
                    _ => new BillingException(502, "The billing provider failed to carry out the request.", ex),
                };
            }
            case SdkTimeoutException:
                return new BillingException(504, "The billing provider did not answer in time.", ex);
            default:
                return new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string? DescribeCancelError(Exception ex)
    {
        if (ex is not ApiException<CancelSubscriptionError> a) return null;
        if (a.Error.TryGetNoContent(out _)) return "Subscription not found.";
        if (a.Error.TryGetCancelSubscriptionErrorResponse(out var body))
        {
            if (body.TryGetErrorListResponse1(out var list) && list.Errors.Count > 0) return string.Join("; ", list.Errors);
            if (body.TryGetSingleErrorResponse1(out var single)) return single.Error;
        }
        return null;
    }

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300];

    /// <summary>Gives every request one total budget across all its Maxio calls.</summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxioServiceCollectionExtensions.RequestBudget);
        return await work(cts.Token);
    }
}
