using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings, ILogger<MaxioGateway> logger)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        for (var page = 1; page <= 50; page++)
        {
            var rows = await CallAsync("ListProducts", () => client.Products.ListProducts(
                new() { Page = page, PerPage = pageSize, IncludeArchived = false }, cancellationToken: ct));
            foreach (var row in rows)
            {
                var p = row?.Product ?? throw InvalidResponse();
                if (p.ProductFamily?.Handle != settings.ProductFamilyHandle || p.ArchivedAt != null ||
                    p.RequireCreditCard == true || string.IsNullOrWhiteSpace(p.Handle)) continue;
                if (string.IsNullOrWhiteSpace(p.Name) || p.PriceInCents is not >= 0 ||
                    p.Interval is not > 0 || p.IntervalUnit == null) throw InvalidResponse();
                var plan = new SubscriptionPlan(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value);
                if (!plans.TryAdd(p.Handle, plan)) throw new BillingException(BillingFailure.CatalogIncomplete);
            }
            if (rows.Count < pageSize) return plans.Values.ToArray();
        }
        throw new BillingException(BillingFailure.CatalogIncomplete);
    }

    public Task<Customer?> FindCustomerAsync(BillingClaim key, CancellationToken ct) =>
        CallAsync<Customer?>("ReadCustomerByReference", async () =>
        {
            try
            {
                var result = await client.Customers.ReadCustomerByReference(new() { Reference = key.Reference }, cancellationToken: ct);
                return CheckCustomer(result.Customer, key.CustomerReference);
            }
            catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
        });

    public Task<Customer> CreateCustomerAsync(BillingClaim key, string email, CancellationToken ct) =>
        CallAsync("CreateCustomer", async () =>
        {
            // Identity has no given/family names. Use non-personal display labels, not a guessed name from email.
            var customer = new CreateCustomer
            {
                FirstName = "eShop", LastName = "Shopper", Email = email, Reference = key.Reference
            };
            var result = await client.Customers.CreateCustomer(new() { Body = new() { Customer = customer } }, NoRetry, ct);
            return CheckCustomer(result.Customer, key.CustomerReference);
        });

    public Task<SubscriptionDetails?> FindSubscriptionAsync(BillingClaim key, CancellationToken ct) =>
        CallAsync<SubscriptionDetails?>("FindSubscription", async () =>
        {
            try
            {
                var result = await client.Subscriptions.FindSubscription(new() { Reference = key.Reference }, cancellationToken: ct);
                return CheckEnrollment(result.Subscription, key);
            }
            catch (ApiException<FindSubscriptionError> e) when (e.StatusCode == HttpStatusCode.NotFound && e.Error.TryGetNoContent(out _))
            {
                return null;
            }
        });

    public Task<SubscriptionDetails> CreateSubscriptionAsync(BillingClaim key, CancellationToken ct) =>
        CallAsync("CreateSubscription", async () =>
        {
            var subscription = new CreateSubscription
            {
                CustomerId = key.CustomerId, ProductHandle = key.ProductHandle, Reference = key.Reference,
                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            };
            var result = await client.Subscriptions.CreateSubscription(new() { Body = new() { Subscription = subscription } }, NoRetry, ct);
            return CheckEnrollment(result.Subscription, key);
        });

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(Customer owner, CancellationToken ct)
    {
        var rows = await CallAsync("ListCustomerSubscriptions", () => client.Customers.ListCustomerSubscriptions(
            new() { CustomerId = owner.Id!.Value }, cancellationToken: ct));
        return rows.Select(row => Details(row?.Subscription, owner.Id!.Value, owner.Reference!)).ToArray();
    }

    private static Customer CheckCustomer(Customer? customer, string reference)
    {
        if (customer?.Id is not > 0 || customer.Reference != reference) throw InvalidResponse();
        return customer;
    }

    private static SubscriptionDetails CheckEnrollment(Subscription? subscription, BillingClaim key)
    {
        var details = Details(subscription, key.CustomerId!.Value, key.CustomerReference);
        if (subscription!.Reference != key.Reference || details.ProductHandle != key.ProductHandle ||
            details.PriceInCents == null || string.IsNullOrWhiteSpace(details.PlanName)) throw InvalidResponse();
        return details;
    }

    private static SubscriptionDetails Details(Subscription? s, int customerId, string customerReference)
    {
        if (s?.Id is not > 0 || s.State == null || s.Customer?.Id != customerId ||
            (s.Customer.Reference != null && s.Customer.Reference != customerReference)) throw InvalidResponse();
        return new(s.Id.Value, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents ?? s.Product?.PriceInCents,
            s.Currency, s.State.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await call();
            logger.LogInformation("Billing {Operation} {Outcome} in {Elapsed} ms; trace {Trace}", operation,
                result is null ? "not found" : "success", Stopwatch.GetElapsedTime(start).TotalMilliseconds, Activity.Current?.TraceId);
            return result;
        }
        catch (SdkException e)
        {
            // Includes unreadable 2xx and malformed typed errors. Never expose SDK messages, URLs or bodies.
            var status = (int?)(e as ApiException)?.StatusCode;
            var failure = status switch
            {
                400 or 422 => BillingFailure.Rejected,
                409 => BillingFailure.Conflict,
                429 or 503 => BillingFailure.Unavailable,
                408 or 504 => BillingFailure.Timeout,
                null when e is SdkTimeoutException => BillingFailure.Timeout,
                null when e is SdkConnectionException => BillingFailure.Unavailable,
                _ => BillingFailure.InvalidResponse
            };
            logger.Log(status is 400 or 409 or 422 ? LogLevel.Warning : LogLevel.Error,
                "Billing {Operation} {Status} {Failure} in {Elapsed} ms; trace {Trace}", operation, status, failure,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, Activity.Current?.TraceId);
            throw new BillingException(failure) { Refused = status is >= 400 and < 500 and not 408 };
        }
    }
}
