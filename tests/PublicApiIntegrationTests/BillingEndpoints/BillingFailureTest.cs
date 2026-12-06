using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Still the real Maxio sandbox: the handler forwards every request to Maxio, then loses the answer to the
/// subscription create. Maxio has acted; the app must settle the outcome by re-reading, not report a failure.
/// </summary>
[TestClass]
public class BillingFailureTest
{
    private sealed class LoseSubscriptionCreateResponse : DelegatingHandler
    {
        public int Lost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Lost);
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    private static HttpClient Client(HttpClient c, string token)
    {
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task LostResponseOnSubscribeIsSettledByReReadingMaxio()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var admin = Client(ProgramTest.NewClient, ApiTokenHelper.GetAdminUserToken());
        var plan = await admin.PostAsync("api/admin/plans", JsonContent.Create(new { name = "Lost " + tag, monthlyPrice = 4.5m, brand = "Other" }));
        Assert.AreEqual(HttpStatusCode.Created, plan.StatusCode, await plan.Content.ReadAsStringAsync());
        var handle = JsonDocument.Parse(await plan.Content.ReadAsStringAsync()).RootElement.GetProperty("handle").GetString()!;

        var loser = new LoseSubscriptionCreateResponse();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .AddHttpMessageHandler(() => loser)));
        var shopper = Client(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var response = await shopper.PostAsync("api/subscriptions", JsonContent.Create(new { planHandle = handle }));
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        Assert.AreEqual(1, loser.Lost, "the create response should have been lost exactly once (no resend of a POST)");
        var id = JsonDocument.Parse(text).RootElement.GetProperty("subscriptionId").GetInt32();
        Assert.AreEqual(handle, JsonDocument.Parse(text).RootElement.GetProperty("planHandle").GetString());

        // tidy up through a normal host
        var normal = Client(ProgramTest.NewClient, ApiTokenHelper.GetNormalUserToken());
        await normal.PostAsync($"api/subscriptions/{id}/cancel", null);
    }
}
