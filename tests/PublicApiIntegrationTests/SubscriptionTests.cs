using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionTests
{
    [TestMethod]
    public async Task LostCreateResponseIsNotRetriedAndEndpointsRequireJwt()
    {
        var fake = new AmbiguousMaxio();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<MaxioClient>();
                services.AddScoped(_ => new MaxioClient(new HttpClient(fake, false), Options.Create(new MaxioOptions
                { ApiKey = "test", BaseUrl = "https://billing.example/", ProductFamilyHandle = "family" })));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "plan" })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var first = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "plan" });
        var second = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual(1, fake.SubscriptionPosts, "An ambiguous create must never be repeated.");
    }

    private sealed class AmbiguousMaxio : HttpMessageHandler
    {
        public int SubscriptionPosts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (path == "/product_families/handle:family/products.json") return Reply("[{\"product\":{\"id\":7,\"handle\":\"plan\",\"archived_at\":null}}]");
            if (path == "/site.json") return Reply("{\"site\":{\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return Reply("{\"customer\":{\"id\":8}}");
            if (path == "/subscriptions/lookup.json") return Reply("{}", HttpStatusCode.NotFound);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionPosts);
                throw new HttpRequestException("Simulated lost response");
            }
            return Reply("{}", HttpStatusCode.NotFound);
        }
        private static Task<HttpResponseMessage> Reply(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
