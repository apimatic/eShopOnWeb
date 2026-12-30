using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class SubscriptionEndpointsTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubscribeUsesOneCustomerAndSubscriptionAndShowsItOnlyToTheShopper(bool loseResponses)
    {
        using var provider = new MaxioTransport(loseResponses, holdSubscription: false);
        using var app = CreateApp(provider);
        using var api = CreateHttpsClient(app);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await api.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await api.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await api.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"))).StatusCode);

        await SignInAsync(api, "demouser@microsoft.com");
        var plans = await api.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual("GBP", plans!.Currency);
        Assert.AreEqual("test-plan", plans.Plans.Single().Handle);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await api.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("outside-family"))).StatusCode);
        Assert.AreEqual(0, provider.CustomerCreates);

        var request = new SubscribeRequest("test-plan");
        var responses = await Task.WhenAll(api.PostAsJsonAsync("api/subscriptions", request),
            api.PostAsJsonAsync("api/subscriptions", request));
        foreach (var response in responses)
        {
            response.EnsureSuccessStatusCode();
            var detail = (await response.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
            Assert.AreEqual(23, detail.Id);
            Assert.AreEqual("test-plan", detail.PlanHandle);
            Assert.AreEqual(1400L, detail.PriceInCents);
            Assert.AreEqual("active", detail.State);
            Assert.IsNotNull(detail.NextBillingAt);
        }

        Assert.AreEqual(loseResponses ? 0 : 1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);

        var mine = await api.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(23, mine!.Subscriptions.Single().Id);
        await SignInAsync(api, "admin@microsoft.com");
        var other = await api.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UnconfirmedSubscriptionIsReconciledWithoutAnotherWrite()
    {
        using var provider = new MaxioTransport(loseResponses: false, holdSubscription: true);
        using var app = CreateApp(provider);
        using var api = CreateHttpsClient(app);
        await SignInAsync(api, "demouser@microsoft.com");

        var request = new SubscribeRequest("test-plan");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await api.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await api.PostAsJsonAsync("api/subscriptions", request)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionCreates);

        provider.PublishSubscription();
        var confirmed = await api.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.AreEqual(23, (await confirmed.Content.ReadFromJsonAsync<SubscriptionDetails>())!.Id);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioTransport provider) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("UseOnlyInMemoryDatabase", "true");
            builder.UseSetting("Maxio:ApiKey", "stub-key");
            builder.UseSetting("Maxio:Subdomain", "ignored");
            builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.UseSetting("Maxio:BaseUrl", $"https://{provider.Host}/gateway");
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        });

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

    private static async Task SignInAsync(HttpClient api, string username)
    {
        api.DefaultRequestHeaders.Authorization = null;
        using var response = await api.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var authentication = (await response.Content.ReadFromJsonAsync<AuthenticateResponse>())!;
        Assert.IsTrue(authentication.Result);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);
    }

    private sealed class MaxioTransport(bool loseResponses, bool holdSubscription) : HttpMessageHandler
    {
        private const string Root = "/gateway";
        private readonly ConcurrentDictionary<string, object> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private (string Reference, object Record) _heldSubscription;
        public string Host { get; } = $"{Guid.NewGuid():N}.billing.example.test";
        public int CustomerCreates;
        public int SubscriptionCreates;

        public void PublishSubscription() => _subscriptions[_heldSubscription.Reference] = _heldSubscription.Record;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            Assert.AreEqual(Host, url.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (Uri.UnescapeDataString(url.AbsolutePath))
            {
                case Root + "/site.json":
                    return Reply(new { site = new { currency = "GBP", relationship_invoicing_enabled = true } });
                case Root + "/product_families/handle:test-family/products.json":
                    return Reply(new[] { new { product = new
                    {
                        handle = "test-plan", name = "Test plan", price_in_cents = 1400, interval = 1, interval_unit = "month"
                    } } });
                case Root + "/customers/lookup.json":
                    return Lookup(_customers, url);
                case Root + "/subscriptions/lookup.json":
                    return Lookup(_subscriptions, url);
                case Root + "/customers/17/subscriptions.json":
                    return Reply(_subscriptions.Values.ToArray());
                case Root + "/customers.json" when request.Method == HttpMethod.Post:
                {
                    Interlocked.Increment(ref CustomerCreates);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                    var response = new { customer = new { id = 17, reference } };
                    _customers[reference] = response;
                    return CompleteWrite(response);
                }
                case Root + "/subscriptions.json" when request.Method == HttpMethod.Post:
                {
                    Interlocked.Increment(ref SubscriptionCreates);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    var subscription = body.RootElement.GetProperty("subscription");
                    var reference = subscription.GetProperty("reference").GetString()!;
                    Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    var response = new { subscription = new
                    {
                        id = 23, customer = new { id = 17 }, reference, state = "active", currency = "GBP",
                        product_price_in_cents = 1400, next_assessment_at = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
                        product = new { handle = "test-plan", name = "Test plan", interval = 1, interval_unit = "month" }
                    } };
                    if (holdSubscription)
                    {
                        _heldSubscription = (reference, response);
                        throw new HttpRequestException("Simulated lost connection before the subscription is visible.");
                    }

                    _subscriptions[reference] = response;
                    return CompleteWrite(response);
                }
                default:
                    throw new AssertFailedException($"Unexpected SDK request path {url.AbsolutePath}");
            }
        }

        private HttpResponseMessage CompleteWrite(object record) => loseResponses
            ? throw new HttpRequestException("Simulated lost connection after the provider committed the record.")
            : Reply(record);

        private static HttpResponseMessage Lookup(ConcurrentDictionary<string, object> records, Uri url)
        {
            var query = System.Web.HttpUtility.ParseQueryString(url.Query);
            var reference = query["reference"]!;
            return records.TryGetValue(reference, out var record) ? Reply(record) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Reply(object record) => new(HttpStatusCode.OK) { Content = JsonContent.Create(record) };
    }
}
