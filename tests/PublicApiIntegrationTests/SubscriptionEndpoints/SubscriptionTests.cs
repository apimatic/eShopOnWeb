using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        var database = Guid.NewGuid().ToString();
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddHttpClient("SubscriptionBilling").ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _host?.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe() =>
        _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });

    [TestMethod]
    public async Task RequiresBearerOnAllRoutes()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task DoubleClickReturnsOneEnrollmentAndAccountReadsCurrentProviderData()
    {
        var auth = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await auth.Content.ReadFromJsonAsync<AuthenticateResponse>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var plans = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual("monthly", plans!.Plans.Single().Handle);
        Assert.AreEqual(0, (await Mine()).Subscriptions.Count);
        Assert.AreEqual(0, _billing.Customers);

        var responses = await Task.WhenAll(Subscribe(), Subscribe(), Subscribe());
        foreach (var response in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var result = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(82, result.Id);
            Assert.AreEqual("active", result.State);
            Assert.AreEqual(1199L, result.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-05-01T00:00:00Z"), result.NextBillingDate);
        }
        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await Mine()).Subscriptions.Single().State);
        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await Mine()).Subscriptions.Count);
    }

    private async Task<MySubscriptionsResponse> Mine() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    [TestMethod]
    public async Task RejectsUnavailablePlansAndIdentityOverridesBeforeWriting()
    {
        foreach (var body in new[] { "{}", "{", """{"planHandle":" "}""", """{"planHandle":"archived"}""",
                     """{"planHandle":"foreign"}""", """{"planHandle":"unknown"}""",
                     """{"planHandle":"monthly","customerId":123}""" })
        {
            var result = await _client.PostAsync("/api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode, body);
        }
        Assert.AreEqual(0, _billing.Customers);
        Assert.AreEqual(0, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task ReconcilesLostCustomerAndSubscriptionResponsesWithoutResending()
    {
        _billing.DropResponses = true;
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(82, (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
        Assert.AreEqual(2, _billing.LostResponses);
    }

    [TestMethod]
    public async Task ReleasesRefusedClaimAndHidesProviderDetails()
    {
        _billing.Refuse = true;
        var rejected = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private details"));
        _billing.Refuse = false;
        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(2, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task MalformedSuccessIsNotAnAbsentCustomer()
    {
        _billing.MalformedCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
        Assert.AreEqual(0, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task ValidatesAgainstLaterPagesAndWaitsForPendingSignup()
    {
        _billing.FullFirstPage = true;
        _billing.PendingFirst = true;
        var plans = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual(201, plans!.Plans.Count);
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("active", (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.State);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task DoesNotResendAnUnconfirmedWrite()
    {
        _billing.Unavailable = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    // Exercise the plugin SDK's actual serialization, envelopes, retries and error types.
    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, Customers, Subscriptions, LostResponses;
        public bool Refuse, MalformedCustomer, Unavailable, DropResponses, FullFirstPage, PendingFirst;
        public string State = "active";
        private volatile string? _customer;
        private volatile string? _enrollment;
        private static readonly object Product = new { name = "Monthly", handle = "monthly",
            price_in_cents = 1500, interval = 1, interval_unit = "month" };

        private object Customer => new { customer = new { id = 71, reference = _customer } };
        private object Enrollment => new
        {
            subscription = new { id = 82, reference = _enrollment, product = Product, customer = new { id = 71 },
                state = State, product_price_in_cents = 1199, currency = "USD", next_assessment_at = "2030-05-01T00:00:00Z" }
        };

        private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };

        private HttpResponseMessage Created(object data)
        {
            if (!DropResponses)
                return Json(data, HttpStatusCode.Created);

            Interlocked.Increment(ref LostResponses);
            throw new HttpRequestException("Simulated disconnect after save");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = QueryHelpers.ParseQuery(uri.Query);
            switch (request.Method.Method, Uri.UnescapeDataString(uri.AbsolutePath))
            {
                case ("GET", "/test-site/product_families/handle:test-family/products.json"):
                    if (FullFirstPage && query["page"] == "1")
                        return Json(Enumerable.Range(1, 200).Select(i => new
                        {
                            product = new { name = $"Plan {i}", handle = $"plan-{i}", price_in_cents = 2000,
                                interval = 1, interval_unit = "month" }
                        }));
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "archived", archived_at = "2020-01-01T00:00:00Z" } },
                        new { product = new { handle = "foreign", product_family = new { handle = "another-family" } } }
                    });
                case ("GET", "/test-site/customers/lookup.json"):
                    if (MalformedCustomer)
                        return Json(new { unexpected = true });
                    return _customer != null && query["reference"].ToString() == _customer
                        ? Json(Customer) : Json(new { }, HttpStatusCode.NotFound);
                case ("POST", "/test-site/customers.json"):
                    Interlocked.Increment(ref Customers);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(75, ct);
                    _customer = customer.GetProperty("reference").GetString();
                    return Created(Customer);
                case ("GET", "/test-site/customers/71/subscriptions.json"):
                    return Json(_enrollment == null ? Array.Empty<object>() : new[] { Enrollment });
                case ("POST", "/test-site/subscriptions.json"):
                    Interlocked.Increment(ref Subscriptions);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(71, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    if (Refuse || Unavailable)
                        return Json(new { errors = new[] { "private details" } },
                            Refuse ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.ServiceUnavailable);
                    await Task.Delay(75, ct);
                    _enrollment = sub.GetProperty("reference").GetString();
                    if (PendingFirst)
                    {
                        State = "pending";
                        var pending = Enrollment;
                        State = "active";
                        return Created(pending);
                    }
                    return Created(Enrollment);
                default:
                    throw new InvalidOperationException("Unexpected billing operation.");
            }
        }
    }
}
