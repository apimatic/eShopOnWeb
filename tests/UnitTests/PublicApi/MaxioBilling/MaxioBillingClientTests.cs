using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.MaxioBilling;

/// <summary>
/// Verifies that <see cref="MaxioBillingClient"/> issues exactly the requests defined by
/// the Maxio OpenAPI specification (paths, query parameters, HTTP Basic authentication,
/// request/response envelopes and the {"errors": [...]} error model) and maps failures
/// onto <see cref="MaxioBillingException"/> / <see cref="MaxioConfigurationException"/>.
/// </summary>
public class MaxioBillingClientTests
{
    private const string ApiKey = "test-api-key";
    private const string Subdomain = "test-site";

    private const string CustomerJson = """
        {"customer":{"id":100430126,"first_name":"Integration","last_name":"Probe","email":"integration-probe@example.com","reference":"eshop-probe-1"}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":95842969,"state":"active","product_price_in_cents":2900,"current_period_ends_at":"2027-01-22T17:09:49+05:00","current_period_started_at":"2026-12-22T17:09:49+05:00","created_at":"2026-12-22T17:09:49+05:00","activated_at":"2026-12-22T17:09:51+05:00","currency":"USD","payment_collection_method":"remittance","product":{"id":7130994,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,"interval":1,"interval_unit":"month"},"customer":{"id":100430126,"email":"integration-probe@example.com","reference":"eshop-probe-1"}}}
        """;

    private static MaxioBillingClient CreateClient(StubHttpMessageHandler handler, MaxioOptions? options = null)
    {
        var httpClient = new HttpClient(handler);
        return new MaxioBillingClient(
            httpClient,
            Options.Create(options ?? new MaxioOptions { ApiKey = ApiKey, Subdomain = Subdomain }),
            NullLogger<MaxioBillingClient>.Instance);
    }

    private static string ExpectedBasicAuthHeader()
        => "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes($"{ApiKey}:x"));

    [Fact]
    public async Task ListProducts_UsesHandlePathWithSpecPaginationAndBasicAuth()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, """
            [{"product":{"id":7126957,"name":"Pro Plan","handle":"eshop-pro","description":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":null,"archived_at":null,"require_credit_card":false,"taxable":false,"product_family":{"id":3023074,"name":"eShopSubscribe","handle":"eshop-subscribe"}}}]
            """);
        var client = CreateClient(handler);

        var products = await client.ListProductsForFamilyAsync("handle:eshop-subscribe");

        var request = handler.LastRequest;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(
            "https://test-site.chargify.com/product_families/handle%3Aeshop-subscribe/products.json?per_page=200&page=1",
            request.RequestUri!.ToString());
        Assert.Equal(ExpectedBasicAuthHeader(), request.Headers.Authorization?.ToString());
        Assert.Equal("application/json", request.Headers.Accept.ToString());

        var product = Assert.Single(products);
        Assert.Equal(7126957, product.Id);
        Assert.Equal("eshop-pro", product.Handle);
        Assert.Equal("Pro Plan", product.Name);
        Assert.Equal(29900, product.PriceInCents);
        Assert.Equal(1, product.Interval);
        Assert.Equal("month", product.IntervalUnit);
        Assert.False(product.RequireCreditCard);
        Assert.Equal("eshop-subscribe", product.ProductFamily?.Handle);
    }

    [Fact]
    public async Task ListProducts_PaginatesUntilShortPage()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, BuildProductPage(200));
        handler.EnqueueJson(HttpStatusCode.OK, BuildProductPage(1));
        var client = CreateClient(handler);

        var products = await client.ListProductsForFamilyAsync("handle:eshop-subscribe");

        Assert.Equal(201, products.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("page=1", handler.Requests[0].RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("page=2", handler.Requests[1].RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindCustomerByReference_SendsLookupQueryAndParsesCustomer()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson);
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("demouser@microsoft.com");

        Assert.Equal(
            "https://test-site.chargify.com/customers/lookup.json?reference=demouser%40microsoft.com",
            handler.LastRequest.RequestUri!.ToString());
        Assert.NotNull(customer);
        Assert.Equal(100430126, customer!.Id);
        Assert.Equal("eshop-probe-1", customer.Reference);
        Assert.Equal("integration-probe@example.com", customer.Email);
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsNullOn404()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.NotFound, string.Empty);
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("nobody@example.com");

        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateCustomer_PostsSpecRequestBodyAndParsesResponse()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.Created, CustomerJson);
        var client = CreateClient(handler);

        var customer = await client.CreateCustomerAsync(new NewMaxioCustomer
        {
            FirstName = "Integration",
            LastName = "Probe",
            Email = "integration-probe@example.com",
            Reference = "eshop-probe-1"
        });

        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
        Assert.Equal("https://test-site.chargify.com/customers.json", handler.LastRequest.RequestUri!.ToString());

        using var document = JsonDocument.Parse(handler.LastRequestBody);
        var body = document.RootElement.GetProperty("customer");
        Assert.Equal("Integration", body.GetProperty("first_name").GetString());
        Assert.Equal("Probe", body.GetProperty("last_name").GetString());
        Assert.Equal("integration-probe@example.com", body.GetProperty("email").GetString());
        Assert.Equal("eshop-probe-1", body.GetProperty("reference").GetString());

        Assert.Equal(100430126, customer.Id);
    }

    [Fact]
    public async Task CreateSubscription_PostsSpecRequestBodyWithRemittanceAndParsesResponse()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson);
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync(new NewMaxioSubscription(42, "basic-plan"));

        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
        Assert.Equal("https://test-site.chargify.com/subscriptions.json", handler.LastRequest.RequestUri!.ToString());

        using var document = JsonDocument.Parse(handler.LastRequestBody);
        var body = document.RootElement.GetProperty("subscription");
        Assert.Equal(42, body.GetProperty("customer_id").GetInt64());
        Assert.Equal("basic-plan", body.GetProperty("product_handle").GetString());
        Assert.Equal("remittance", body.GetProperty("payment_collection_method").GetString());

        Assert.Equal(95842969, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("basic-plan", subscription.Product?.Handle);
        Assert.Equal(2900, subscription.ProductPriceInCents);
        Assert.Equal(2900, subscription.Product?.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(new DateTimeOffset(2027, 1, 22, 17, 9, 49, TimeSpan.FromHours(5)), subscription.CurrentPeriodEndsAt);
    }

    [Fact]
    public async Task ListCustomerSubscriptions_UsesCustomerPathAndUnwrapsEnvelope()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
        var client = CreateClient(handler);

        var subscriptions = await client.ListCustomerSubscriptionsAsync(100430126);

        Assert.Equal(
            "https://test-site.chargify.com/customers/100430126/subscriptions.json",
            handler.LastRequest.RequestUri!.ToString());
        var subscription = Assert.Single(subscriptions);
        Assert.Equal(95842969, subscription.Id);
    }

    [Fact]
    public async Task UnprocessableEntity_IsThrownWithParsedErrorMessages()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the $29.00 balance"]}""");
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => client.CreateSubscriptionAsync(new NewMaxioSubscription(42, "basic-plan")));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("No payment method was on file", exception.Errors.Single(), StringComparison.Ordinal);
        Assert.Contains("createSubscription", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnprocessableEntity_WithAttributeKeyedErrors_StillExtractsMessages()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.UnprocessableEntity, """{"errors":{"customer":["Email address: cannot be blank."]}}""");
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => client.CreateCustomerAsync(new NewMaxioCustomer { FirstName = "A", LastName = "B", Email = "", Reference = "r" }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Email address: cannot be blank.", exception.Errors.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerError_IsThrownWithStatusCode()
    {
        var handler = new StubHttpMessageHandler();
        handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("upstream blew up", Encoding.UTF8, "text/plain")
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => client.ListCustomerSubscriptionsAsync(1));

        Assert.Equal(500, exception.StatusCode);
    }

    [Fact]
    public async Task TransportFailure_IsThrownWithoutStatusCode()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueException(new HttpRequestException("connection refused"));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => client.FindCustomerByReferenceAsync("x"));

        Assert.Null(exception.StatusCode);
        Assert.Contains("Failed to reach the Maxio API", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_IsFlaggedOnException()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueException(new TaskCanceledException("timed out"));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(
            () => client.FindCustomerByReferenceAsync("x"));

        Assert.True(exception.IsTimeout);
    }

    [Fact]
    public async Task MissingApiKey_ThrowsConfigurationException()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");
        var client = CreateClient(handler, new MaxioOptions { Subdomain = Subdomain });

        var exception = await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => client.ListCustomerSubscriptionsAsync(1));

        Assert.Contains("Maxio:ApiKey", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingSubdomainAndBaseUrl_ThrowsConfigurationException()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");
        var client = CreateClient(handler, new MaxioOptions { ApiKey = ApiKey });

        var exception = await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => client.ListCustomerSubscriptionsAsync(1));

        Assert.Contains("Maxio:BaseUrl", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidBaseUrl_ThrowsConfigurationException()
    {
        var handler = new StubHttpMessageHandler();
        var client = CreateClient(handler, new MaxioOptions { ApiKey = ApiKey, BaseUrl = "not-a-uri" });

        await Assert.ThrowsAsync<MaxioConfigurationException>(
            () => client.ListCustomerSubscriptionsAsync(1));
    }

    [Fact]
    public async Task BaseUrlOverride_IsUsedVerbatim()
    {
        var handler = new StubHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = ApiKey,
            Subdomain = "ignored-when-base-url-set",
            BaseUrl = "https://billing.example.test/maxio-api/"
        });

        await client.ListCustomerSubscriptionsAsync(1);

        Assert.Equal(
            "https://billing.example.test/maxio-api/customers/1/subscriptions.json",
            handler.LastRequest.RequestUri!.ToString());
    }

    private static string BuildProductPage(int count)
    {
        var items = Enumerable.Range(1, count).Select(i =>
            "{\"product\":{\"id\":" + i +
            ",\"name\":\"Plan " + i + "\"" +
            ",\"handle\":\"plan-" + i + "\"" +
            ",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}");
        return "[" + string.Join(",", items) + "]";
    }
}