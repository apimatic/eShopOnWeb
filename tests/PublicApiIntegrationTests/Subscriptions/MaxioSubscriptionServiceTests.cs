using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.eShopWeb.PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var body = "[{\"product\":{\"handle\":\"basic-plan\",\"name\":\"Basic\",\"price_in_cents\":2900}}]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static (MaxioSubscriptionService Service, Stub Stub) Create()
    {
        var stub = new Stub();
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" }
            });
        var settings = Options.Create(new MaxioSettings { ApiKey = "test", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new MaxioSubscriptionService(client, settings, NullLogger<MaxioSubscriptionService>.Instance), stub);
    }

    [TestMethod]
    public async Task SubscribeToUnofferedPlan_IsRejectedBeforeAnyWrite()
    {
        var (service, stub) = Create();

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() =>
            service.SubscribeAsync(new SubscriberIdentity("a@b.c", "a@b.c"), "not-offered", CancellationToken.None));

        Assert.AreEqual(SubscriptionFailure.BadRequest, ex.Failure);
        foreach (var r in stub.Requests) Assert.AreEqual(HttpMethod.Get, r.Method);
    }

    [TestMethod]
    public void CustomerReference_IsDeterministicAndCaseInsensitive()
    {
        Assert.AreEqual(MaxioSubscriptionService.ReferenceFor("A@B.c"), MaxioSubscriptionService.ReferenceFor(" a@b.C "));
    }

    [TestMethod]
    public async Task BaseUrlOverride_IsUsedVerbatim()
    {
        var stub = new Stub();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" }
        };
        options.Server.Production.Us.BaseUrl = "http://override.example:8081";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var service = new MaxioSubscriptionService(client,
            Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);

        await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual("override.example", stub.Requests[0].RequestUri!.Host);
        Assert.AreEqual(8081, stub.Requests[0].RequestUri!.Port);
    }
}
