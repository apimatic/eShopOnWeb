using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioClientTests
{
    [Fact]
    public async Task Lookup_uses_spec_path_and_basic_auth_and_treats_404_as_absent()
    {
        HttpRequestMessage? captured = null;
        var client = CreateClient(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) };
        });

        var result = await client.GetCustomerByReferenceAsync("eshop-web:demo@example.com");

        Assert.Null(result);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal("/customers/lookup.json?reference=eshop-web%3Ademo%40example.com", captured.RequestUri!.PathAndQuery);
        Assert.Equal(
            "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")),
            captured.Headers.Authorization!.ToString());
        Assert.Equal("application/json", captured.Headers.Accept.First().MediaType);
    }

    [Fact]
    public async Task Create_subscription_deserializes_envelope()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("{\"subscription\":{\"id\":77,\"state\":\"active\",\"reference\":\"ref\",\"product_price_in_cents\":29900}}", Encoding.UTF8, "application/json")
        });

        var result = await client.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = "eshop-pro",
                CustomerId = 42,
                Reference = "ref"
            }
        });

        Assert.Equal(77, result.Id);
        Assert.Equal("active", result.State);
        Assert.Equal(29900, result.ProductPriceInCents);
    }

    [Fact]
    public async Task Unprocessable_response_exposes_spec_error_messages()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("{\"errors\":[\"Product handle is invalid\",\"Email is invalid\"]}", Encoding.UTF8, "application/json")
        });

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() =>
            client.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = "bad-handle",
                    CustomerId = 42,
                    Reference = "ref"
                }
            }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Equal(new[] { "Product handle is invalid", "Email is invalid" }, exception.Errors);
    }

    [Fact]
    public void Base_url_override_is_used_verbatim_instead_of_the_subdomain_template()
    {
        var options = new MaxioOptions
        {
            Subdomain = "should-not-be-used",
            BaseUrl = "https://maxio.example.test/api/"
        };

        Assert.Equal("https://maxio.example.test/api/", options.ResolveBaseAddress().AbsoluteUri);
        Assert.Equal(
            "https://subdomain-template.chargify.com/",
            new MaxioOptions { Subdomain = "subdomain-template" }.ResolveBaseAddress().AbsoluteUri);
    }

    private static MaxioClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var http = new HttpClient(new StubHandler(responder))
        {
            BaseAddress = new Uri("https://maxio.example.test/")
        };
        http.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")));
        return new MaxioClient(http, NullLogger<MaxioClient>.Instance);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
