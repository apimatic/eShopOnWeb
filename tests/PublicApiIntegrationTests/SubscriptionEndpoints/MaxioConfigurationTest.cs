using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationTest
{
    [DataTestMethod]
    [DataRow(null, "https://my-site.chargify.com/customers/lookup.json")]
    [DataRow("http://billing.internal:8080/maxio", "http://billing.internal:8080/maxio/customers/lookup.json")]
    public async Task SendsToTheSubdomainUnlessABaseUrlReplacesIt(string? baseUrl, string expected)
    {
        var handler = new CapturingHandler();
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioServiceCollectionExtensions.Configure(options,
            new MaxioOptions { ApiKey = "test-key", Subdomain = "my-site", BaseUrl = baseUrl });
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);

        await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = "r" });

        Assert.AreEqual(expected, handler.Last!.RequestUri!.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")),
            handler.Last.Headers.Authorization!.ToString());
    }

    private class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{ "customer": { "id": 1 } }""", Encoding.UTF8, "application/json")
            });
        }
    }
}
