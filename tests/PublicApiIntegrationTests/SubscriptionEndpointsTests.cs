using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string MySubscriptionsPath = "/api/my-subscriptions";
    private const string PlanHandle = "monthly-test";
    private const string ArchivedHandle = "archived-test";
    private const string CardRequiredHandle = "requires-card";
    private const string PlanName = "Test Monthly";
    private const string PlanDescription = "Test plan description";
    private const string Currency = "CAD";
    private const long PriceInCents = 1299;
    private const string Alice = "alice@example.test";
    private const string Bob = "bob@example.test";
    private const string Password = "Test-Only!234";
    private const string ApiKey = "fake-maxio-api-key";
    private const string ProviderSecret = "fake-provider-private-value";
    private static readonly string BasicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:X"));
    private static readonly DateTimeOffset NextBilling = new(2031, 2, 3, 4, 5, 6, TimeSpan.Zero);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [DataTestMethod]
    [DataRow("GET", PlansPath)]
    [DataRow("POST", SubscribePath)]
    [DataRow("GET", MySubscriptionsPath)]
    public async Task SubscriptionEndpointsRequireBearerAuthentication(string method, string path)
    {
        using var app = new SubscriptionApi();
        using var client = app.CreateApiClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = PlanHandle });
        }

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsTrue(response.Headers.WwwAuthenticate.Any(header => header.Scheme == "Bearer"));
        Assert.AreEqual(0, app.Provider.Requests.Count);
    }

    [TestMethod]
    public async Task PlansComeFromConfiguredFamilyAndUseProviderPriceAndCurrency()
    {
        using var app = new SubscriptionApi();
        using var client = app.CreateApiClient();
        await SignInAsync(app, client, Alice);

        using var response = await client.GetAsync(PlansPath);
        var json = await ReadBillingJsonAsync(app, client, response, HttpStatusCode.OK);
        var plan = json.EnumerateArray().Single();

        AssertProperties(plan, "handle", "name", "description", "priceInCents", "currency", "interval", "intervalUnit");
        Assert.AreEqual(new SubscriptionPlan(PlanHandle, PlanName, PlanDescription, PriceInCents, Currency, 1, "month"),
            plan.Deserialize<SubscriptionPlan>(WebJson));
        CollectionAssert.AreEquivalent(new[] { FakeMaxio.PlansRequest, FakeMaxio.SiteRequest }, app.Provider.Requests.ToArray());
    }

    [TestMethod]
    public async Task InvalidAndOutOfScopeHandlesNeverReachCustomerOrSubscriptionOperations()
    {
        using var app = new SubscriptionApi();
        using var client = app.CreateApiClient();
        await SignInAsync(app, client, Alice);

        foreach (var handle in new[] { null, "", "  ", new string('p', 256) })
        {
            using var response = await SubscribeAsync(client, handle);
            await ReadBillingJsonAsync(app, client, response, HttpStatusCode.BadRequest);
        }
        Assert.AreEqual(0, app.Provider.Requests.Count);

        foreach (var handle in new[] { "other-family-plan", ArchivedHandle, CardRequiredHandle, PlanHandle.ToUpperInvariant() })
        {
            using var response = await SubscribeAsync(client, handle);
            await ReadBillingJsonAsync(app, client, response, HttpStatusCode.NotFound);
        }
        CollectionAssert.AreEqual(Enumerable.Repeat(FakeMaxio.PlansRequest, 4).ToArray(), app.Provider.Requests.ToArray());
    }

    [DataTestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task EnrollmentIsReplaySafeAndSubscriptionsAreIsolatedByAuthenticatedUser(
        bool relationshipInvoicingEnabled, string collectionMethod)
    {
        using var app = new SubscriptionApi(relationshipInvoicingEnabled: relationshipInvoicingEnabled);
        using var alice = app.CreateApiClient();
        using var bob = app.CreateApiClient();
        var aliceId = await SignInAsync(app, alice, Alice);
        var bobId = await SignInAsync(app, bob, Bob);

        using var createdResponse = await SubscribeAsync(alice, PlanHandle);
        var created = ReadSubscription(await ReadBillingJsonAsync(app, alice, createdResponse, HttpStatusCode.Created));
        Assert.IsTrue(created.Id > 0);
        Assert.AreEqual(new SubscriptionDetails(created.Id, PlanHandle, PlanName, PriceInCents, Currency, "active", NextBilling), created);

        using var replayResponse = await SubscribeAsync(alice, PlanHandle);
        Assert.AreEqual(created, ReadSubscription(await ReadBillingJsonAsync(app, alice, replayResponse, HttpStatusCode.OK)));
        Assert.AreEqual(1, app.Provider.SubscriptionWrites.Count);

        using var noSubscriptions = await bob.GetAsync(MySubscriptionsPath);
        Assert.AreEqual(0, (await ReadBillingJsonAsync(app, bob, noSubscriptions, HttpStatusCode.OK)).GetArrayLength());

        using var bobResponse = await SubscribeAsync(bob, PlanHandle);
        var bobsSubscription = ReadSubscription(await ReadBillingJsonAsync(app, bob, bobResponse, HttpStatusCode.Created));
        Assert.AreNotEqual(created.Id, bobsSubscription.Id);

        using var aliceList = await alice.GetAsync(MySubscriptionsPath);
        using var bobList = await bob.GetAsync(MySubscriptionsPath);
        Assert.AreEqual(created, ReadSubscription((await ReadBillingJsonAsync(app, alice, aliceList, HttpStatusCode.OK)).EnumerateArray().Single()));
        Assert.AreEqual(bobsSubscription, ReadSubscription((await ReadBillingJsonAsync(app, bob, bobList, HttpStatusCode.OK)).EnumerateArray().Single()));
        CollectionAssert.AreEquivalent(new[] { ($"eshop-user-{aliceId}", Alice), ($"eshop-user-{bobId}", Bob) },
            app.Provider.CustomerWrites.ToArray());
        var writes = app.Provider.SubscriptionWrites.ToArray();
        Assert.AreEqual(2, writes.Length);
        Assert.IsTrue(writes.All(write => write.CollectionMethod == collectionMethod));
        Assert.AreNotEqual(writes[0].CustomerId, writes[1].CustomerId);
        Assert.AreNotEqual(writes[0].Reference, writes[1].Reference);
        Assert.AreNotEqual(writes[0].Token, writes[1].Token);
    }

    [TestMethod]
    public async Task OverlappingEnrollmentsReconcileProviderConflictWithoutAnotherWrite()
    {
        using var app = new SubscriptionApi(ConflictMode.Overlap);
        using var client = app.CreateApiClient();
        var userId = await SignInAsync(app, client, Alice);
        app.Provider.AddCustomer($"eshop-user-{userId}", Alice);

        var first = SubscribeAsync(client, PlanHandle);
        await app.Provider.FirstWriteArrived.WaitAsync(TimeSpan.FromSeconds(10));
        using var secondResponse = await SubscribeAsync(client, PlanHandle);
        using var firstResponse = await first;

        var created = ReadSubscription(await ReadBillingJsonAsync(app, client, secondResponse, HttpStatusCode.Created));
        Assert.AreEqual(created, ReadSubscription(await ReadBillingJsonAsync(app, client, firstResponse, HttpStatusCode.OK)));
        Assert.AreEqual(1, app.Provider.ConflictCount);
        var writes = app.Provider.SubscriptionWrites.ToArray();
        Assert.AreEqual(2, writes.Length);
        Assert.AreEqual(writes[0], writes[1]);
    }

    [TestMethod]
    public async Task UnconfirmedProviderConflictReturnsSanitizedProblemWithoutRetryingWrite()
    {
        using var app = new SubscriptionApi(ConflictMode.Always);
        using var client = app.CreateApiClient();
        await SignInAsync(app, client, Alice);

        using var response = await SubscribeAsync(client, PlanHandle);
        var problem = await ReadBillingJsonAsync(app, client, response, HttpStatusCode.Conflict);

        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(409, problem.GetProperty("status").GetInt32());
        StringAssert.Contains(problem.GetProperty("title").GetString(), "could not be confirmed");
        Assert.AreEqual(1, app.Provider.ConflictCount);
        Assert.AreEqual(1, app.Provider.SubscriptionWrites.Count);
    }

    private static async Task<string> SignInAsync(SubscriptionApi app, HttpClient client, string email)
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = email, Email = email };
        var result = await users.CreateAsync(user, Password);
        Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(error => error.Code)));

        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = email, password = Password });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(auth);
        Assert.IsTrue(auth.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(auth.Token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return user.Id;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? handle) =>
        client.PostAsJsonAsync(SubscribePath, new { planHandle = handle });

    private static async Task<JsonElement> ReadBillingJsonAsync(SubscriptionApi app, HttpClient client,
        HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.AreEqual(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var privateValues = new[] { ApiKey, BasicCredentials, ProviderSecret, app.SigningKey, Password, Alice, Bob,
            client.DefaultRequestHeaders.Authorization!.Parameter!, "eshop-user-", "eshop-sub-" };
        var headerValues = response.Headers.Concat(response.Content.Headers).SelectMany(header => header.Value).ToArray();
        foreach (var value in privateValues.Concat(app.Provider.SubscriptionWrites.Select(write => write.Token)))
        {
            Assert.IsFalse(body.Contains(value, StringComparison.Ordinal), "Billing response body contains a private value.");
            Assert.IsFalse(headerValues.Any(header => header.Contains(value, StringComparison.Ordinal)),
                "Billing response headers contain a private value.");
        }
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private static void AssertProperties(JsonElement json, params string[] names) =>
        CollectionAssert.AreEquivalent(names, json.EnumerateObject().Select(property => property.Name).ToArray());

    private static SubscriptionDetails ReadSubscription(JsonElement json)
    {
        AssertProperties(json, "id", "planHandle", "planName", "priceInCents", "currency", "state", "nextBillingDate");
        return json.Deserialize<SubscriptionDetails>(WebJson)!;
    }

    private sealed class SubscriptionApi(ConflictMode mode = ConflictMode.None, bool relationshipInvoicingEnabled = true)
        : WebApplicationFactory<Program>
    {
        public FakeMaxio Provider { get; } = new(mode, relationshipInvoicingEnabled);
        public string SigningKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings = new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["baseUrls:WebBase"] = "https://shop.example.test/",
                ["Authentication:JwtSigningKey"] = SigningKey,
                ["Maxio:ApiKey"] = ApiKey,
                ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl,
                ["Maxio:ProductFamilyHandle"] = "storefront-test"
            };
            builder.UseEnvironment("Testing"); // Do not load Development user secrets.
            foreach (var setting in settings)
            {
                // Program reads the signing key and database selection before builder.Build().
                builder.UseSetting(setting.Key, setting.Value);
            }
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
            {
                UseIsolatedDatabase<CatalogContext>(services);
                UseIsolatedDatabase<AppIdentityDbContext>(services);
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => Provider);
            });
        }

        private static void UseIsolatedDatabase<TContext>(IServiceCollection services) where TContext : DbContext
        {
            services.RemoveAll<DbContextOptions<TContext>>();
            services.AddSingleton(new DbContextOptionsBuilder<TContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        }

        public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });
    }

    private enum ConflictMode { None, Overlap, Always }

    private sealed class FakeMaxio(ConflictMode mode, bool relationshipInvoicingEnabled) : HttpMessageHandler
    {
        private const string Prefix = "/stub/maxio/";
        public const string BaseUrl = "https://billing.example.test" + Prefix;
        public const string PlansRequest = "GET " + Prefix + "product_families/handle:storefront-test/products.json?page=1&per_page=200";
        public const string SiteRequest = "GET " + Prefix + "site.json";

        private sealed record Customer(long Id, string Reference, string Email);
        public sealed record SubscriptionWrite(long CustomerId, string PlanHandle, string Reference, string Token, string CollectionMethod);
        private sealed record Enrollment(long Id, SubscriptionWrite Write, Customer Customer);

        private readonly ConcurrentDictionary<string, Customer> _customers = new();
        private readonly ConcurrentDictionary<string, Enrollment> _subscriptions = new();
        private readonly ConcurrentDictionary<string, byte> _tokens = new();
        private readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _winnerStored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _lastId;
        private int _writeArrivals;
        private int _conflicts;

        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<(string Reference, string Email)> CustomerWrites { get; } = new();
        public ConcurrentQueue<SubscriptionWrite> SubscriptionWrites { get; } = new();
        public int ConflictCount => Volatile.Read(ref _conflicts);
        public Task FirstWriteArrived => _firstWrite.Task;

        public void AddCustomer(string reference, string email) =>
            Assert.IsTrue(_customers.TryAdd(reference, new Customer(Interlocked.Increment(ref _lastId), reference, email)));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("https://billing.example.test", uri.GetLeftPart(UriPartial.Authority));
            StringAssert.StartsWith(uri.AbsolutePath, Prefix);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(BasicCredentials, request.Headers.Authorization?.Parameter);
            var route = $"{request.Method} {uri.AbsolutePath}";
            Requests.Enqueue($"{route}{uri.Query}");

            switch (route)
            {
                case "GET " + Prefix + "product_families/handle:storefront-test/products.json":
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Json(HttpStatusCode.OK, new[]
                    {
                        new { product = Product(PlanHandle) },
                        new { product = Product(ArchivedHandle, NextBilling) },
                        new { product = Product(CardRequiredHandle, requiresCreditCard: true) },
                        new { product = Product("") }
                    });
                case SiteRequest:
                    return Json(HttpStatusCode.OK, new
                    {
                        site = new { currency = Currency, relationship_invoicing_enabled = relationshipInvoicingEnabled, api_key = ApiKey }
                    });
                case "GET " + Prefix + "customers/lookup.json":
                    return _customers.TryGetValue(Reference(uri), out var customer)
                        ? Json(HttpStatusCode.OK, new { customer }) : new(HttpStatusCode.NotFound);
                case "POST " + Prefix + "customers.json":
                    var data = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    var reference = data.GetProperty("reference").GetString()!;
                    var email = data.GetProperty("email").GetString()!;
                    CustomerWrites.Enqueue((reference, email));
                    AddCustomer(reference, email);
                    return Json(HttpStatusCode.Created, new { customer = _customers[reference] });
                case "GET " + Prefix + "subscriptions/lookup.json":
                    return _subscriptions.TryGetValue(Reference(uri), out var enrollment)
                        ? Json(HttpStatusCode.OK, SubscriptionEnvelope(enrollment)) : new(HttpStatusCode.NotFound);
                case "POST " + Prefix + "subscriptions.json":
                    return await EnrollAsync(request, cancellationToken);
            }

            if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var segments = uri.AbsolutePath[Prefix.Length..].Split('/');
                if (segments.Length == 3 && segments[0] == "customers" && long.TryParse(segments[1], out var customerId))
                {
                    Assert.IsTrue(_customers.Values.Any(entry => entry.Id == customerId));
                    return Json(HttpStatusCode.OK, _subscriptions.Values.Where(entry => entry.Customer.Id == customerId)
                        .Select(SubscriptionEnvelope).ToArray());
                }
            }
            throw new InvalidOperationException($"Unexpected fake Maxio route: {route}");
        }

        private async Task<HttpResponseMessage> EnrollAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var subscription = data.GetProperty("subscription");
            var write = new SubscriptionWrite(subscription.GetProperty("customer_id").GetInt64(),
                subscription.GetProperty("product_handle").GetString()!, subscription.GetProperty("reference").GetString()!,
                data.GetProperty("uniqueness_token").GetString()!, subscription.GetProperty("payment_collection_method").GetString()!);
            Assert.AreEqual(PlanHandle, write.PlanHandle);
            Assert.IsFalse(string.IsNullOrWhiteSpace(write.Token));
            var customer = _customers.Values.Single(entry => entry.Id == write.CustomerId);
            SubscriptionWrites.Enqueue(write);

            // Hold the first write before storing anything so both API requests see a missing subscription.
            if (mode == ConflictMode.Overlap && Interlocked.Increment(ref _writeArrivals) == 1)
            {
                _firstWrite.TrySetResult();
                await _winnerStored.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            var enrollment = new Enrollment(Interlocked.Increment(ref _lastId), write, customer);
            if (mode == ConflictMode.Always || !_tokens.TryAdd(write.Token, 0) || !_subscriptions.TryAdd(write.Reference, enrollment))
            {
                Interlocked.Increment(ref _conflicts);
                return Json(HttpStatusCode.Conflict, new { errors = new[] { ProviderSecret, write.Token, ApiKey } });
            }
            _winnerStored.TrySetResult();
            return Json(HttpStatusCode.Created, SubscriptionEnvelope(enrollment));
        }

        private static string Reference(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["reference"].Single()!;

        private static object Product(string handle, DateTimeOffset? archivedAt = null, bool? requiresCreditCard = null) => new
        {
            handle, name = PlanName, description = PlanDescription, price_in_cents = PriceInCents,
            interval = 1, interval_unit = "month", archived_at = archivedAt, require_credit_card = requiresCreditCard,
            private_metadata = ProviderSecret
        };

        private static object SubscriptionEnvelope(Enrollment enrollment) => new
        {
            subscription = new
            {
                id = enrollment.Id, state = "active", currency = Currency, product = Product(enrollment.Write.PlanHandle),
                customer = enrollment.Customer, reference = enrollment.Write.Reference, product_price_in_cents = PriceInCents,
                next_assessment_at = NextBilling, uniqueness_token = enrollment.Write.Token, payment_profile = ProviderSecret
            }
        };

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
    }
}
