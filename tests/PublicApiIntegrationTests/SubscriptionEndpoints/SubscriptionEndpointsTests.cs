using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string Password = "ContractTest!1";
    private const string Shopper = "shopper@example.invalid";
    private const string OtherShopper = "other@example.invalid";
    private const string Plan = "contract-plan";
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string AccountPath = "/api/my-subscriptions";

    [TestMethod]
    public async Task BrowseEnrollReplayAndList_AreAuthenticatedAndScopedToCaller()
    {
        var upstream = new MaxioDouble();
        using var factory = new BillingFactory(upstream);
        using var shopper = factory.CreateApiClient();
        using var other = factory.CreateApiClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync(PlansPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync(AccountPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.PostAsJsonAsync(SubscribePath, new { productHandle = Plan })).StatusCode);
        await AuthenticateAsync(factory, shopper, Shopper);
        await AuthenticateAsync(factory, other, OtherShopper);

        var plans = await shopper.GetFromJsonAsync<SubscriptionPlan[]>(PlansPath);
        Assert.AreEqual(Plan, plans!.Single().ProductHandle);
        Assert.AreEqual(1299L, plans.Single().PriceInCents);
        Assert.AreEqual("CAD", plans.Single().Currency);
        Assert.AreEqual(0, (await shopper.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Length);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await shopper.PostAsJsonAsync(SubscribePath, new { productHandle = "foreign-plan" })).StatusCode);
        Assert.AreEqual(0, upstream.CustomerWrites);

        var results = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => shopper.PostAsJsonAsync(SubscribePath, new { productHandle = Plan })));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        var enrolled = await results[0].Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(enrolled, await results[1].Content.ReadFromJsonAsync<SubscriptionDetails>());
        Assert.AreEqual(1499L, enrolled!.PriceInCents); // contract price, not the product's more recent catalog price
        Assert.AreEqual("active", enrolled.State);
        Assert.IsNotNull(enrolled.NextBillingDate);
        Assert.AreEqual(1, upstream.CustomerWrites);
        Assert.AreEqual(1, upstream.SubscriptionWrites);
        Assert.AreEqual(enrolled, (await shopper.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Single());
        Assert.AreEqual(0, (await other.GetFromJsonAsync<SubscriptionDetails[]>(AccountPath))!.Length);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AmbiguousWrite_IsReconciledOrHeldWithoutResending(bool committed)
    {
        var upstream = new MaxioDouble { LoseCreateResponse = true, CommitBeforeLosingResponse = committed };
        using var factory = new BillingFactory(upstream);
        using var shopper = factory.CreateApiClient();
        await AuthenticateAsync(factory, shopper, Shopper);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable,
            (await shopper.PostAsJsonAsync(SubscribePath, new { productHandle = Plan })).StatusCode);
        Assert.AreEqual(committed ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable,
            (await shopper.PostAsJsonAsync(SubscribePath, new { productHandle = Plan })).StatusCode);
        Assert.AreEqual(1, upstream.SubscriptionWrites);
    }

    private static async Task AuthenticateAsync(BillingFactory factory, HttpClient client, string email)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email }, Password);
        Assert.IsTrue(result.Succeeded);
        using var login = await client.PostAsJsonAsync("/api/authenticate", new { username = email, password = Password });
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token), "The seeded test user could not authenticate.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private sealed class BillingFactory(MaxioDouble upstream) : WebApplicationFactory<Program>
    {
        public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false
        });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("BillingTests")
                .UseSetting("UseOnlyInMemoryDatabase", "true")
                .UseSetting("Maxio:ApiKey", "contract-test-key")
                .UseSetting("Maxio:BaseUrl", "https://maxio.test/contract-prefix")
                .UseSetting("Maxio:ProductFamilyHandle", "test-family")
                .UseSetting("Jwt:SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                var database = Guid.NewGuid().ToString();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.Configure<HttpClientFactoryOptions>("MaxioClient", options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = upstream));
            });
        }
    }

    private sealed class MaxioDouble : HttpMessageHandler
    {
        private string? _ownerReference;
        private object? _subscription;
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public bool LoseCreateResponse { get; init; }
        public bool CommitBeforeLosingResponse { get; init; }

        private static object Product(string handle, string family = "test-family", bool requiresCard = false) => new
        {
            handle, name = "Contract Plan", price_in_cents = 1299, interval = 1, interval_unit = "month",
            require_credit_card = requiresCard, product_family = new { handle = family }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.IsTrue(request.RequestUri!.Host == "maxio.test", "The configured base URL must override the server template.");
            Assert.IsTrue(request.Headers.Authorization?.ToString() == "Basic " +
                Convert.ToBase64String(Encoding.UTF8.GetBytes("contract-test-key:x")), "Invalid billing authentication.");
            var uri = request.RequestUri;
            const string prefix = "/contract-prefix/";
            Assert.IsTrue(uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal));
            switch (request.Method.Method, uri.AbsolutePath[prefix.Length..])
            {
                case ("GET", "site.json"):
                    return Json(HttpStatusCode.OK, new { site = new { id = 42, subdomain = "test-site", currency = "CAD", test = true, relationship_invoicing_enabled = true } });
                case ("GET", "product_families/handle:test-family/products.json"):
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Json(HttpStatusCode.OK, new[] { new { product = Product(Plan) }, new { product = Product("card-plan", requiresCard: true) } });
                case ("GET", "products/handle/" + Plan + ".json"):
                    return Json(HttpStatusCode.OK, new { product = Product(Plan) });
                case ("GET", "products/handle/foreign-plan.json"):
                    return Json(HttpStatusCode.OK, new { product = Product("foreign-plan", "another-family") });
                case ("GET", "customers/lookup.json"):
                    return uri.Query == "?reference=" + _ownerReference
                        ? Json(HttpStatusCode.OK, new { customer = new { id = 71, reference = _ownerReference } })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "customers.json"):
                    CustomerWrites++;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var customer = body.RootElement.GetProperty("customer");
                        Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                        _ownerReference = customer.GetProperty("reference").GetString();
                    }
                    return Json(HttpStatusCode.OK, new { customer = new { id = 71, reference = _ownerReference } });
                case ("GET", "customers/71/subscriptions.json"):
                    return Json(HttpStatusCode.OK, _subscription is null ? Array.Empty<object>() : new[] { _subscription });
                case ("POST", "subscriptions.json"):
                    SubscriptionWrites++;
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual(4, subscription.EnumerateObject().Count());
                        Assert.AreEqual(71, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual(Plan, subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        if (!LoseCreateResponse || CommitBeforeLosingResponse)
                            _subscription = new { subscription = new { id = 72, reference = subscription.GetProperty("reference").GetString(),
                                state = "active", currency = "CAD", product_price_in_cents = 1499, next_assessment_at = "2030-01-01T12:00:00Z",
                                product = Product(Plan), customer = new { id = 71, reference = _ownerReference } } };
                    }
                    if (LoseCreateResponse) throw new HttpRequestException("Simulated loss of the provider's response.");
                    return Json(HttpStatusCode.Created, _subscription!);
                default:
                    Assert.Fail("Unexpected Maxio operation.");
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status) { Content = JsonContent.Create(value) };
    }
}
