using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string MySubscriptionsPath = "/api/my-subscriptions";
    private const string DemoUser = "demouser@microsoft.com";
    private const string AdminUser = "admin@microsoft.com";
    private const string Family = "test-family";
    private const string PlanHandle = "monthly";
    private const int ProductId = 42;
    private const int PlanPrice = 1299;
    private const int SubscriptionPrice = 1099;
    private const string Currency = "CAD";
    private const string NextBillingDate = "2030-01-15T12:00:00Z";
    private const string MaxioBaseUrl = "https://maxio.example.test/custom/prefix";
    private const string TransportError = "simulated upstream transport failure";

    [TestMethod]
    [DataRow("GET", PlansPath)]
    [DataRow("POST", SubscribePath)]
    [DataRow("GET", MySubscriptionsPath)]
    public async Task SubscriptionRoutesRequireAuthentication(string method, string path)
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (request.Method == HttpMethod.Post)
            request.Content = JsonContent.Create(new { planHandle = PlanHandle });

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, maxio.RequestCount);
    }

    [TestMethod]
    public async Task PlansReturnOnlyAvailableProductsWithPublicFields()
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var response = await client.GetAsync(PlansPath);

        var plans = await ReadJsonAsync(response, HttpStatusCode.OK);
        AssertPlan(plans.EnumerateArray().Single(), PlanPrice);
    }

    [TestMethod]
    public async Task SubscribeCreatesOnceAndReturnsTheSameSubscriptionOnReplay()
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var first = await client.PostAsJsonAsync(SubscribePath, new { planHandle = PlanHandle });
        var created = await ReadJsonAsync(first, HttpStatusCode.Created);
        AssertSubscription(created, 1001);

        using var second = await client.PostAsJsonAsync(SubscribePath, new { planHandle = PlanHandle });
        var replayed = await ReadJsonAsync(second, HttpStatusCode.OK);
        AssertSubscription(replayed, 1001);
        Assert.AreEqual(1, maxio.CustomerCreateCalls);
        Assert.AreEqual(1, maxio.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task AConflictIsReconciledByReferenceAndNotTreatedAsACreate()
    {
        using var maxio = new FakeMaxioHandler { ConflictAfterSubscriptionCreate = true };
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var response = await client.PostAsJsonAsync(SubscribePath, new { planHandle = PlanHandle });

        AssertSubscription(await ReadJsonAsync(response, HttpStatusCode.OK), 1001);
        Assert.AreEqual(1, maxio.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task UsersCanSubscribeToTheSamePlanButOnlySeeTheirOwnSubscription()
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var demo = CreateClient(factory);
        using var admin = CreateClient(factory);
        await SignInAsync(demo, DemoUser);
        await SignInAsync(admin, AdminUser);

        using var demoCreated = await demo.PostAsJsonAsync(SubscribePath, new { planHandle = PlanHandle });
        AssertSubscription(await ReadJsonAsync(demoCreated, HttpStatusCode.Created), 1001);
        using var adminBefore = await admin.GetAsync(MySubscriptionsPath);
        Assert.AreEqual(0, (await ReadJsonAsync(adminBefore, HttpStatusCode.OK)).GetArrayLength());

        using var adminCreated = await admin.PostAsJsonAsync(SubscribePath, new { planHandle = PlanHandle });
        AssertSubscription(await ReadJsonAsync(adminCreated, HttpStatusCode.Created), 1002);
        using var demoList = await demo.GetAsync(MySubscriptionsPath);
        using var adminList = await admin.GetAsync(MySubscriptionsPath);
        AssertSubscription((await ReadJsonAsync(demoList, HttpStatusCode.OK)).EnumerateArray().Single(), 1001);
        AssertSubscription((await ReadJsonAsync(adminList, HttpStatusCode.OK)).EnumerateArray().Single(), 1002);
        CollectionAssert.AreEquivalent(new[] { DemoUser, AdminUser }, maxio.CustomerEmails.ToArray());
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":null}")]
    [DataRow("{\"planHandle\":\"   \"}")]
    public async Task InvalidPlanHandleReturnsBadRequestWithoutCallingMaxio(string json)
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(SubscribePath, content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, maxio.RequestCount);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("archived")]
    [DataRow("card-required")]
    public async Task UnavailablePlanHandleReturnsNotFoundWithoutCreatingAnything(string planHandle)
    {
        using var maxio = new FakeMaxioHandler();
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var response = await client.PostAsJsonAsync(SubscribePath, new { planHandle });

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreateCalls);
        Assert.AreEqual(0, maxio.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task PlansReturnServiceUnavailableWithoutLeakingUpstreamErrorDetails()
    {
        using var maxio = new FakeMaxioHandler { FailSiteRequest = true };
        using var factory = new SubscriptionApiFactory(maxio);
        using var client = CreateClient(factory);
        await SignInAsync(client, DemoUser);

        using var response = await client.GetAsync(PlansPath);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(TransportError, StringComparison.Ordinal));
        Assert.AreEqual(1, maxio.RequestCount);
    }

    private static HttpClient CreateClient(SubscriptionApiFactory factory) => factory.CreateClient(new()
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private static async Task SignInAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new
        {
            username,
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login is { Result: true } && !string.IsNullOrEmpty(login.Token), $"Login failed for {username}.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static void AssertPlan(JsonElement plan, int price)
    {
        Assert.AreEqual(PlanHandle, plan.GetProperty("handle").GetString());
        Assert.AreEqual("Monthly membership", plan.GetProperty("name").GetString());
        Assert.AreEqual(price, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(Currency, plan.GetProperty("currency").GetString());
        Assert.AreEqual(1, plan.GetProperty("interval").GetInt32());
        Assert.AreEqual("month", plan.GetProperty("intervalUnit").GetString());
    }

    private static void AssertSubscription(JsonElement subscription, int id)
    {
        Assert.AreEqual(id, subscription.GetProperty("id").GetInt32());
        AssertPlan(subscription.GetProperty("plan"), SubscriptionPrice);
        Assert.AreEqual(SubscriptionPrice, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(Currency, subscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(new DateTimeOffset(2030, 1, 15, 12, 0, 0, TimeSpan.Zero),
            subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
    }

    private sealed class SubscriptionApiFactory(FakeMaxioHandler handler) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Make these settings available even to registration code before WebApplication.Build().
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:BaseUrl"] = MaxioBaseUrl,
                ["Maxio:ProductFamilyHandle"] = Family,
                ["Maxio:ApiKey"] = "dummy-maxio-api-key"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureTestServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => handler));
    }

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Customer> _customers = new();
        private readonly Dictionary<string, Subscription> _subscriptions = new();
        private readonly HashSet<string> _uniquenessTokens = new();

        public int RequestCount { get; private set; }
        public int CustomerCreateCalls { get; private set; }
        public int SubscriptionCreateCalls { get; private set; }
        public IEnumerable<string> CustomerEmails => _customers.Values.Select(customer => customer.Email);
        public bool FailSiteRequest { get; init; }
        public bool ConflictAfterSubscriptionCreate { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            var uri = request.RequestUri!;
            var address = uri.GetLeftPart(UriPartial.Path);
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (request.Method == HttpMethod.Get)
            {
                switch (address)
                {
                    case MaxioBaseUrl + "/site.json":
                        if (FailSiteRequest) throw new HttpRequestException(TransportError);
                        return Json(new { site = new { currency = Currency, test = true, relationship_invoicing_enabled = true } });
                    case MaxioBaseUrl + "/product_families/handle:" + Family + "/products.json":
                        Assert.AreEqual("false", query["include_archived"].ToString());
                        AssertPage(query["page"].ToString(), query["per_page"].ToString());
                        return Json(new[]
                        {
                            new { product = Product() },
                            new { product = Product(ProductId + 1, "archived", archivedAt: NextBillingDate) },
                            new { product = Product(ProductId + 2, "card-required", requireCreditCard: true) }
                        });
                    case MaxioBaseUrl + "/customers/lookup.json":
                        return _customers.TryGetValue(query["reference"].ToString(), out var customer)
                            ? Json(new { customer = CustomerWire(customer) }) : NotFound();
                    case MaxioBaseUrl + "/subscriptions/lookup.json":
                        return _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription)
                            ? Json(SubscriptionWire(subscription)) : NotFound();
                    case MaxioBaseUrl + "/subscriptions.json":
                        AssertPage(query["page"].ToString(), query["per_page"].ToString());
                        var customerId = int.Parse(query["customer_id"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                        return Json(_subscriptions.Values.Where(row => row.Customer.Id == customerId).Select(SubscriptionWire).ToArray());
                }
            }
            else if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                switch (address)
                {
                    case MaxioBaseUrl + "/customers.json":
                        CustomerCreateCalls++;
                        var customer = body.GetProperty("customer");
                        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
                        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
                        var createdCustomer = new Customer(101 + _customers.Count, RequiredString(customer, "reference"),
                            RequiredString(customer, "email"));
                        _customers.Add(createdCustomer.Reference, createdCustomer);
                        return Json(new { customer = CustomerWire(createdCustomer) });
                    case MaxioBaseUrl + "/subscriptions.json":
                        SubscriptionCreateCalls++;
                        var subscription = body.GetProperty("subscription");
                        Assert.AreEqual(ProductId, subscription.GetProperty("product_id").GetInt32());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        Assert.IsTrue(_uniquenessTokens.Add(RequiredString(body, "uniqueness_token")));
                        var customerId = subscription.GetProperty("customer_id").GetInt32();
                        var owner = _customers.Values.Single(row => row.Id == customerId);
                        var createdSubscription = new Subscription(1001 + _subscriptions.Count, RequiredString(subscription, "reference"), owner);
                        _subscriptions.Add(createdSubscription.Reference, createdSubscription);
                        return ConflictAfterSubscriptionCreate ? new HttpResponseMessage(HttpStatusCode.Conflict)
                            : Json(SubscriptionWire(createdSubscription), HttpStatusCode.Created);
                }
            }

            throw new InvalidOperationException($"Unexpected Maxio request: {request.Method} {uri}");
        }

        private static void AssertPage(string page, string pageSize)
        {
            Assert.AreEqual("1", page);
            Assert.AreEqual("200", pageSize);
        }

        private static string RequiredString(JsonElement body, string property)
        {
            var value = body.GetProperty(property).GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(value), $"Expected Maxio field '{property}'.");
            return value!;
        }

        private static object Product(int id = ProductId, string handle = PlanHandle, string? archivedAt = null,
            bool requireCreditCard = false) => new
        {
            id, handle, name = "Monthly membership", price_in_cents = PlanPrice, interval = 1,
            interval_unit = "month", archived_at = archivedAt, require_credit_card = requireCreditCard
        };

        private static object CustomerWire(Customer customer) => new { id = customer.Id, reference = customer.Reference };

        private static object SubscriptionWire(Subscription row) => new
        {
            subscription = new
            {
                id = row.Id, reference = row.Reference, customer = CustomerWire(row.Customer), product = Product(),
                product_price_in_cents = SubscriptionPrice, currency = Currency, state = "active",
                next_assessment_at = NextBillingDate
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

        private sealed record Customer(int Id, string Reference, string Email);
        private sealed record Subscription(int Id, string Reference, Customer Customer);
    }
}
