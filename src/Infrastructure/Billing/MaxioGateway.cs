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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    internal static BillingException InvalidResponse() => new(502, "Billing returned an incomplete or inconsistent response.");
}

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
    ILogger<MaxioGateway> logger)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200, maxPages = 25;
        var plans = new List<SubscriptionPlan>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; page <= maxPages; page++)
        {
            var products = await CallAsync("ListProducts", () => client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct));
            logger.LogInformation("Billing catalog page {Page}, {Count} products", page, products.Count);
            foreach (var row in products)
            {
                var p = row?.Product ?? throw BillingException.InvalidResponse();
                if (p.ProductFamily?.Handle != settings.Value.ProductFamilyHandle || p.ArchivedAt != null
                    || p.RequireCreditCard == true || p.RequireShippingAddress == true
                    || string.IsNullOrWhiteSpace(p.Handle) || string.IsNullOrWhiteSpace(p.Name)
                    || p.PriceInCents is not >= 0 || p.Interval is not > 0 || p.IntervalUnit == null)
                    continue;
                if (!handles.Add(p.Handle)) return new(plans, true);
                plans.Add(new(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value));
            }
            if (products.Count < pageSize) return new(plans, false);
        }
        return new(plans, true);
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("ReadCustomerByReference", () => client.Customers.ReadCustomerByReference(
                new() { Reference = reference }, cancellationToken: ct));
            return RequireOwnedCustomer(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<Customer> CreateCustomerAsync(string email, string reference, CancellationToken ct)
    {
        var result = await CallAsync("CreateCustomer", () => client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new() { Email = email, FirstName = "eShop", LastName = "Shopper", Reference = reference } }
        }, NoRetry, ct));
        return RequireOwnedCustomer(result.Customer, reference);
    }

    private static Customer RequireOwnedCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw BillingException.InvalidResponse();

    public async Task<IReadOnlyList<Subscription>> ListAsync(int id, string customerReference, CancellationToken ct)
    {
        var results = await CallAsync("ListCustomerSubscriptions", () => client.Customers.ListCustomerSubscriptions(
            new() { CustomerId = id }, cancellationToken: ct));
        return results.Select(r => RequireOwnedSubscription(r?.Subscription, id, customerReference)).ToList();
    }

    public async Task<Subscription?> FindEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            var result = await CallAsync("FindSubscription", () => client.Subscriptions.FindSubscription(
                new() { Reference = claim.Reference }, cancellationToken: ct));
            var found = MatchEnrollment(result.Subscription, claim);
            if (found.State != SubscriptionState.FailedToCreate) return found;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // Also check for enrollments created without an eShop reference.
        }
        var subscriptions = await ListAsync(claim.CustomerId!.Value, claim.CustomerReference, ct);
        var matches = subscriptions.Where(s => s.State != SubscriptionState.FailedToCreate &&
            (s.Reference == claim.Reference || (s.Product?.Handle == claim.ProductHandle &&
                s.Product?.ProductFamily?.Handle == settings.Value.ProductFamilyHandle))).ToList();
        if (matches.Count > 1) throw BillingException.InvalidResponse();
        if (matches.Count == 0) return null;
        return matches[0].Reference == claim.Reference ? MatchEnrollment(matches[0], claim) : matches[0];
    }

    public async Task<Subscription> CreateEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        var result = await CallAsync("CreateSubscription", () => client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new()
            {
                CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference,
                PaymentCollectionMethod = CollectionMethod.Remittance,
                // Omit SDK defaults so signup and communications follow site policy.
                DeferSignup = null, DunningCommunicationDelayEnabled = null
            } }
        }, NoRetry, ct));
        var subscription = MatchEnrollment(result.Subscription, claim);
        if (subscription.State == SubscriptionState.FailedToCreate)
            throw new BillingException(422, "The subscription could not be created.");
        return subscription;
    }

    private static Subscription RequireOwnedSubscription(Subscription? s, int customerId, string customerReference)
    {
        if (s is not { Id: > 0, State: not null } || s.Customer?.Id != customerId || s.Customer.Reference != customerReference)
            throw BillingException.InvalidResponse();
        return s;
    }

    private static Subscription MatchEnrollment(Subscription? subscription, BillingClaim claim)
    {
        var s = RequireOwnedSubscription(subscription, claim.CustomerId!.Value, claim.CustomerReference);
        if (s.Reference != claim.Reference || s.Product?.Handle != claim.ProductHandle ||
            string.IsNullOrWhiteSpace(s.Product?.Name) || (s.ProductPriceInCents ?? s.Product?.PriceInCents) == null)
            throw BillingException.InvalidResponse();
        return s;
    }

    public static SubscriptionSummary Summary(Subscription s) => new(s.Id!.Value, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents, s.Currency, s.Product?.Interval, s.Product?.IntervalUnit?.Value,
        s.State!.Value, s.NextAssessmentAt);

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> send)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await send();
            logger.LogInformation("Billing {Operation} completed in {Ms} ms, trace {Trace}", operation,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, Activity.Current?.TraceId);
            return result;
        }
        catch (SdkException ex)
        {
            var status = (int?)(ex as ApiException)?.StatusCode;
            var level = status is 401 or 403 || ex is ResponseDeserializationException ? LogLevel.Error :
                status == 404 ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level,
                "Billing {Operation} returned {Status} ({Kind}), trace {Trace}", operation, status,
                ex.GetType().Name, Activity.Current?.TraceId);
            throw;
        }
    }
}
