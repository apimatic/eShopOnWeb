using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Options;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioBillingClientTests
{
    private static readonly MaxioOptions TestOptions = new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family"
    };

    private static (MaxioBillingClient Client, StubHandler Handler) CreateClient(params (HttpStatusCode Status, string Body)[] responses)
    {
        var handler = new StubHandler(responses);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://test-site.chargify.com/") };
        var client = new MaxioBillingClient(httpClient, Microsoft.Extensions.Options.Options.Create(TestOptions), NullLogger<MaxioBillingClient>.Instance);
        return (client, handler);
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsNull_WhenNotFound()
    {
        var (client, _) = CreateClient((HttpStatusCode.NotFound, ""));

        var customer = await client.FindCustomerByReferenceAsync("user-1");

        Assert.Null(customer);
    }

    [Fact]
    public async Task FindCustomerByReference_MapsCustomer_WhenFound()
    {
        var body = """{"customer":{"id":42,"reference":"user-1","first_name":"Jane","last_name":"Doe","email":"jane@example.com"}}""";
        var (client, _) = CreateClient((HttpStatusCode.OK, body));

        var customer = await client.FindCustomerByReferenceAsync("user-1");

        Assert.NotNull(customer);
        Assert.Equal(42, customer!.Id);
        Assert.Equal("user-1", customer.Reference);
        Assert.Equal("Jane", customer.FirstName);
        Assert.Equal("jane@example.com", customer.Email);
    }

    [Fact]
    public async Task EnsureCustomer_CreatesCustomer_WhenLookupMisses()
    {
        var createBody = """{"customer":{"id":7,"reference":"user-1","first_name":"Jane","last_name":"Doe","email":"jane@example.com"}}""";
        var (client, handler) = CreateClient(
            (HttpStatusCode.NotFound, ""),
            (HttpStatusCode.Created, createBody));

        var customer = await client.EnsureCustomerAsync("user-1", "Jane", "Doe", "jane@example.com");

        Assert.Equal(7, customer.Id);
        Assert.Equal(2, handler.SentRequests.Count);
        Assert.Contains("customers.json", handler.SentRequests[1].RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, handler.SentRequests[1].Method);
    }

    [Fact]
    public async Task ListSubscriptionPlans_ParsesBareArrayResponse()
    {
        var body = """
        [{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},
          {"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}}]
        """;
        var (client, _) = CreateClient((HttpStatusCode.OK, body));

        var plans = await client.ListSubscriptionPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("month", plans[0].IntervalUnit);
    }

    [Fact]
    public async Task ListSubscriptionPlans_RequestsFamilyByHandle()
    {
        var (client, handler) = CreateClient((HttpStatusCode.OK, "[]"));

        await client.ListSubscriptionPlansAsync();

        var uri = handler.SentRequests[0].RequestUri!.ToString();
        Assert.Contains("product_families/handle%3Atest-family/products.json", uri);
    }

    [Fact]
    public async Task CreateSubscription_RetriesWithInvoiceCollection_WhenPaymentMethodRequired()
    {
        var errorBody = """{"errors":["No payment method was on file for the $299.00 balance"]}""";
        var successBody = """{"subscription":{"id":99,"state":"active","product":{"handle":"eshop-pro","name":"Pro Plan"},"product_price_in_cents":29900,"current_period_ends_at":"2027-01-21T15:55:58+05:00"}}""";
        var (client, handler) = CreateClient(
            (HttpStatusCode.UnprocessableEntity, errorBody),
            (HttpStatusCode.Created, successBody));

        var subscription = await client.CreateSubscriptionAsync("user-1", "eshop-pro");

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.ProductHandle);
        Assert.Equal(2027, subscription.CurrentPeriodEndsAt!.Value.Year);

        var retryBody = await handler.SentRequests[1].Content!.ReadAsStringAsync();
        Assert.Contains("\"payment_collection_method\":\"invoice\"", retryBody);
    }

    [Fact]
    public async Task CreateSubscription_DoesNotRetry_OnOtherValidationErrors()
    {
        var errorBody = """{"errors":{"product_handle":["is not a valid product handle"]}}""";
        var (client, handler) = CreateClient((HttpStatusCode.UnprocessableEntity, errorBody));

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateSubscriptionAsync("user-1", "bad-handle"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Single(handler.SentRequests);
        Assert.Contains("is not a valid product handle", exception.Message);
    }

    [Fact]
    public void ResolveBaseUrl_PrefersExplicitOverride()
    {
        var options = new MaxioOptions { BaseUrl = "https://custom.example.com/api/", Subdomain = "ignored" };
        Assert.Equal("https://custom.example.com/api", options.ResolveBaseUrl());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesFromSubdomain()
    {
        var options = new MaxioOptions { Subdomain = "acme" };
        Assert.Equal("https://acme.chargify.com", options.ResolveBaseUrl());
    }

    [Fact]
    public void ResolveBaseUrl_Throws_WhenNothingConfigured()
    {
        var options = new MaxioOptions();
        Assert.Throws<InvalidOperationException>(() => options.ResolveBaseUrl());
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses;

        public StubHandler(IEnumerable<(HttpStatusCode Status, string Body)> responses)
        {
            _responses = new Queue<(HttpStatusCode, string)>(responses);
        }

        public List<HttpRequestMessage> SentRequests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentRequests.Add(request);
            if (request.Content != null)
            {
                // Buffer content so tests can read it after the request completes.
                await request.Content.LoadIntoBufferAsync();
            }

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("No stubbed response queued for request: " + request.RequestUri);
            }

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}