using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    private enum ClaimOutcome { Released, Unknown }

    // ----------------------------------------------------- Maxio call boundary

    /// <summary>One total budget for everything an endpoint does; every SDK call gets its token.</summary>
    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>Calls a Maxio operation that reports errors as a raw status (no typed error body).</summary>
    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        try
        {
            return await operation(token);
        }
        catch (ApiException<RawError> ex)
        {
            throw Refusal(ex, ex.Error.ReadAsString());
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, token);
        }
    }

    /// <summary>Calls a Maxio operation with a typed error; <paramref name="describe"/> reads the reason from its error body.</summary>
    private async Task<T> CallA<T, TError>(Func<CancellationToken, Task<T>> operation, Func<TError, string?> describe, CancellationToken token)
        where TError : ApiError
    {
        try
        {
            return await operation(token);
        }
        catch (ApiException<TError> ex)
        {
            string? reason = describe(ex.Error);
            if (reason == null && ex.Error.TryGetRawError(out var raw)) reason = raw.ReadAsString();
            throw Refusal(ex, reason);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, token);
        }
    }

    private BillingException Refusal(ApiException ex, string? reason)
    {
        var status = (int)ex.StatusCode;
        reason = string.IsNullOrWhiteSpace(reason) ? null : Truncate(reason.Trim(), 400);
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri, reason);

        // 401/403/429 are about this application's credentials and quota, not about the caller's request.
        if (status is 401 or 403) return new BillingException(502, "The billing system rejected the application's credentials.", ex);
        if (status == 429) return new BillingException(503, "The billing system is busy; try again shortly.", ex);
        if (status == 404) return new BillingException(404, reason ?? "Not found in the billing system.", ex);
        if (status is >= 400 and < 500) return new BillingException(status == 400 ? 422 : status, reason ?? "The billing system refused the request.", ex);
        return new BillingException(502, "The billing system failed to process the request.", ex);
    }

    private BillingException Translate(Exception ex, CancellationToken token)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio returned a body that could not be read (status {Status}).", (int)rde.StatusCode);
                return new BillingException(502, "The billing system returned a response that could not be processed.", rde);
            case ApiException api:
                return Refusal(api, null);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out.");
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio was unreachable.");
                return new BillingException(503, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or could not be applied.");
                return new BillingException(502, "The billing system credentials are not usable.", ex);
            case OperationCanceledException when token.IsCancellationRequested:
                return new BillingException(504, "The billing request took too long.", ex);
            default:
                throw ex is SdkException ? new BillingException(502, "The billing system call failed.", ex) : ExceptionRethrow(ex);
        }
    }

    private static Exception ExceptionRethrow(Exception ex) => ex;

    private static string? Er(bool ok, ErrorListResponse1? body) => ok && body != null ? string.Join("; ", body.Errors) : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // --------------------------------------------------------------- claims

    private async Task ClaimAsync(string key, CancellationToken token)
    {
        if (await TryInsertClaimAsync(key, token)) return;

        var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, token);
        if (existing != null && DateTimeOffset.UtcNow - existing.CreatedAt > StaleClaimAfter)
        {
            // A claim nobody settled (a crashed or unknown-outcome request) must not block the operation forever.
            _db.MaxioWriteClaims.Remove(new MaxioWriteClaim { ClaimKey = key });
            try { await _db.SaveChangesAsync(token); } catch (DbUpdateException) { }
            _db.ChangeTracker.Clear();
            if (await TryInsertClaimAsync(key, token)) return;
        }
        throw new BillingException(409, "The same request is already being processed. Try again shortly.");
    }

    private async Task<bool> TryInsertClaimAsync(string key, CancellationToken token)
    {
        var claim = new MaxioWriteClaim { ClaimKey = key, State = MaxioWriteClaim.STATE_IN_PROGRESS, CreatedAt = DateTimeOffset.UtcNow };
        _db.MaxioWriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(token);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseAsync(string key, ClaimOutcome outcome)
    {
        try
        {
            _db.ChangeTracker.Clear();
            if (outcome == ClaimOutcome.Unknown)
            {
                // Kept (marked unknown) so the same write is not repeated until the claim goes stale.
                var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
                if (claim != null)
                {
                    claim.State = MaxioWriteClaim.STATE_UNKNOWN;
                    await _db.SaveChangesAsync();
                }
                return;
            }
            _db.MaxioWriteClaims.Remove(new MaxioWriteClaim { ClaimKey = key });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Key}.", key);
        }
    }

    // ------------------------------------------------------------- reading

    private async Task<(List<Product> Products, bool Complete)> ListOfferedProductsAsync(CancellationToken token)
    {
        var products = new List<Product>();
        for (var page = 1; page <= PRODUCT_PAGE_CAP; page++)
        {
            var current = page;
            var batch = await Call(t => _client.Products.ListProducts(new R.Products.ListProductsRequest { Page = current, PerPage = PER_PAGE }, cancellationToken: t), token);
            products.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null && p.Id != null && !string.IsNullOrEmpty(p.Handle)));
            if (batch.Count < PER_PAGE) return (products, true);
        }
        return (products, false);
    }

    private async Task<ProductResponse?> ReadProductOrNullAsync(int id, CancellationToken token)
    {
        try { return await Call(t => _client.Products.ReadProduct(new R.Products.ReadProductRequest { ProductId = id }, cancellationToken: t), token); }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken token)
    {
        try { return (await Call(t => _client.Products.ReadProductByHandle(new R.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), token)).Product; }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<int> FindOrCreateFamilyAsync(CancellationToken token)
    {
        var families = await Call(t => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), token);
        var found = families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == FAMILY_HANDLE && f.Id != null);
        if (found != null) return found.Id!.Value;

        try
        {
            var created = await CallA<ProductFamilyResponse, CreateProductFamilyError>(
                t => _client.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FAMILY_HANDLE } }
                }, cancellationToken: t),
                e => Er(e.TryGetErrorListResponse1(out var b), b), token);
            return created.ProductFamily.Id ?? throw new BillingException(502, "Maxio did not return the plan family.");
        }
        catch (BillingException ex) when (ex.StatusCode is 503 or 504)
        {
            families = await Call(t => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), token);
            var settled = families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == FAMILY_HANDLE && f.Id != null)?.Id;
            if (settled == null) throw;
            return settled.Value;
        }
    }

    private async Task<List<ProductPricePoint>> ListPricePointsAsync(int productId, CancellationToken token)
    {
        var all = new List<ProductPricePoint>();
        for (var page = 1; page <= PRICE_POINT_PAGE_CAP; page++)
        {
            var current = page;
            var batch = await Call(t => _client.ProductPricePoints.ListProductPricePoints(new R.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = productId,
                Page = current,
                PerPage = PER_PAGE,
                CurrencyPrices = true,
            }, cancellationToken: t), token);
            all.AddRange(batch.PricePoints);
            if (batch.PricePoints.Count < PER_PAGE) return all;
        }
        throw new BillingException(502, "Could not read all of the plan's price points.");
    }

    private async Task<Subscription?> TryReadSubscriptionAsync(int id, CancellationToken token)
    {
        try { return (await Call(t => _client.Subscriptions.ReadSubscription(new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), token)).Subscription; }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    /// <summary>Reads a subscription and requires it to belong to the caller; anything else answers 404 (no existence leak).</summary>
    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken token)
    {
        var sub = await TryReadSubscriptionAsync(id, token);
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
        return sub;
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken token)
    {
        try { return (await Call(t => _client.Subscriptions.FindSubscription(new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t), token)).Subscription; }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<List<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var all = new List<Subscription>();
        for (var page = 1; page <= SUBSCRIPTION_PAGE_CAP; page++)
        {
            var current = page;
            var batch = await Call(t => _client.Subscriptions.ListSubscriptions(new R.Subscriptions.ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = current,
                PerPage = PER_PAGE,
            }, cancellationToken: t), token);
            all.AddRange(batch.Select(b => b.Subscription));
            if (batch.Count < PER_PAGE) return all;
        }
        throw new BillingException(502, "Could not verify your existing subscriptions.");
    }

    private async Task<int> FindOrCreateCustomerAsync(string user, CancellationToken token)
    {
        var found = await TryReadCustomerAsync(user, token);
        if (found != null) return found.Value;

        var claimKey = $"customer:{user}";
        try
        {
            await ClaimAsync(claimKey, token);
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            // Another request is creating this shopper's customer: wait for it instead of creating a second.
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            var settled = await TryReadCustomerAsync(user, token);
            if (settled == null) throw;
            return settled.Value;
        }

        var outcome = ClaimOutcome.Released;
        try
        {
            var email = user.Contains('@') ? user : null;
            if (email == null) throw new BillingException(422, "Your account has no email address, which billing requires.");
            var local = email[..email.IndexOf('@')];
            try
            {
                var created = await CallA<CustomerResponse, CreateCustomerError>(
                    t => _client.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user }
                        }
                    }, cancellationToken: t),
                    e => e.TryGetCustomerErrorResponse1(out var b) ? b.Errors?.ToString() : null, token);
                return created.Customer.Id ?? throw new BillingException(502, "Maxio did not return the customer.");
            }
            catch (BillingException ex) when (ex.StatusCode is 503 or 504)
            {
                var again = await TryReadCustomerAsync(user, token);
                if (again != null) return again.Value;
                outcome = ClaimOutcome.Unknown;
                throw;
            }
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken token)
    {
        try
        {
            var customer = (await Call(t => _client.Customers.ReadCustomerByReference(new R.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), token)).Customer;
            return customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken token)
    {
        if ((sub.BalanceInCents ?? 0) != 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid
            || sub.State == SubscriptionState.SoftFailure || sub.State == SubscriptionState.Suspended)
        {
            return false;
        }

        for (var page = 1; page <= INVOICE_PAGE_CAP; page++)
        {
            var current = page;
            var batch = await Call(t => _client.Invoices.ListInvoices(new R.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = current,
                PerPage = PER_PAGE,
            }, cancellationToken: t), token);
            foreach (var invoice in batch.Invoices)
            {
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (batch.Invoices.Count < PER_PAGE) return true;
        }
        // Never answer "paid" from a truncated walk.
        throw new BillingException(502, "Could not determine whether the subscription is paid.");
    }

    // ------------------------------------------------------------- mapping

    private static PlanDto ToPlan(Product p, int? brandId) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval == null ? null : $"{p.Interval} {p.IntervalUnit?.Value}",
        BrandId = brandId,
    };

    private static SubscriptionDto ToSubscription(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        Plan = s.Product == null ? null : new PlanSummaryDto { Id = s.Product.Id, Handle = s.Product.Handle, Name = s.Product.Name },
        BalanceOwed = (s.BalanceInCents ?? 0) / 100m,
        NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
    };

    private static bool IsEnded(SubscriptionState? state) =>
        state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate;

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static long ToCents(decimal amount, string field)
    {
        var cents = amount * 100m;
        if (cents != decimal.Truncate(cents) || cents > int.MaxValue)
        {
            throw new BillingException(400, $"{field} must be a positive amount with at most two decimal places.");
        }
        return (long)cents;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }
}
