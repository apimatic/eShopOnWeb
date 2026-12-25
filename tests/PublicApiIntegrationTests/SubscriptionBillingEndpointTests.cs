using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingEndpointTests
{
    private const string ShopperEmail = "demouser@microsoft.com";
    private const string ApiKey = "fake-integration-test-api-key";
    private const string Subdomain = "integration-test-site";
    private const string FamilyHandle = "eshop-test-family";
    private const string PlanHandle = "basic-plan";
    private const string ForeignPlan = "other-family-plan";
    private const string ProviderOrigin = "https://billing.example.invalid";
    private const string Prefix = "/prefix";
    private const string Site = Prefix + "/site.json";
    private const string FamilyProducts = Prefix + "/product_families/handle:" + FamilyHandle + "/products.json";
    private const string Customers = Prefix + "/customers.json";
    private const string CustomerLookup = Prefix + "/customers/lookup.json";
    private const string Subscriptions = Prefix + "/subscriptions.json";
    private const string SubscriptionLookup = Prefix + "/subscriptions/lookup.json";
    private const int CustomerId = 73;
    private const int SubscriptionId = 84;
    private static readonly DateTimeOffset BillingDate = new(2030, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AssessmentDate = BillingDate.AddDays(2);

    [TestMethod]
    public async Task CommittedCreatesWithLostResponsesAreReconciledBeforeEnrollmentReturns()
    {
        using var provider = new BillingProvider { DropCreateResponses = true };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory);

        using var response = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var enrollment = await ReadAsync<Enrollment>(response);
        Assert.AreEqual("existing", enrollment.Outcome);
        var expected = new SubscriptionDto(SubscriptionId, PlanHandle, "Basic", 2700L, "USD", 1, "month",
            "trialing", BillingDate, AssessmentDate);
        Assert.AreEqual(expected, enrollment.Subscription);

        // Inspect the wire traffic before any replay or account GET can reconcile either write.
        var calls = provider.Calls.ToArray();
        var writeFlow = calls.Where(c => c.Path is CustomerLookup or Customers or SubscriptionLookup or Subscriptions)
            .Select(c => $"{c.Method} {c.Path}").ToArray();
        CollectionAssert.AreEqual(new[]
        {
            $"GET {CustomerLookup}", $"POST {Customers}", $"GET {CustomerLookup}",
            $"GET {SubscriptionLookup}", $"GET {Subscriptions}", $"POST {Subscriptions}", $"GET {SubscriptionLookup}"
        }, writeFlow, string.Join(", ", writeFlow));

        var customer = calls.Single(c => c.Path == Customers).Body.GetProperty("customer");
        Assert.AreEqual(ShopperEmail, customer.GetProperty("email").GetString());
        AssertLookupReferences(calls, CustomerLookup, customer.GetProperty("reference").GetString());
        var subscription = calls.Single(c => c.Method == "POST" && c.Path == Subscriptions).Body.GetProperty("subscription");
        Assert.AreEqual(CustomerId, subscription.GetProperty("customer_id").GetInt32());
        Assert.AreEqual(PlanHandle, subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
        AssertLookupReferences(calls, SubscriptionLookup, subscription.GetProperty("reference").GetString());

        using var replay = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(enrollment, await ReadAsync<Enrollment>(replay));

        var beforeAccountRead = provider.Calls.Count;
        provider.SubscriptionState = "past_due";
        using var accountResponse = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, accountResponse.StatusCode);
        var account = await ReadAsync<SubscriptionList>(accountResponse);
        Assert.AreEqual(expected with { State = "past_due" }, account.Subscriptions.Single());
        Assert.IsFalse(account.IsPartial);
        Assert.IsFalse(account.CustomerPending);
        Assert.AreEqual(0, account.PendingPlanHandles.Count);
        var accountReads = provider.Calls.Skip(beforeAccountRead)
            .Where(c => c.Path == Subscriptions && c.Method == "GET").ToArray();
        CollectionAssert.AreEqual(new[] { "1", "2" }, accountReads.Select(c => c.Query("page")).ToArray());
        Assert.IsTrue(accountReads.All(c => c.Query("customer_id") == CustomerId.ToString()));
        AssertOneCreateEach(provider);
    }

    [TestMethod]
    public async Task PartialCatalogAtPageCapRejectsEvenAPlanSeenOnTheFirstPageWithoutWrites()
    {
        using var provider = new BillingProvider { CatalogNeverEndsWithinCap = true };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory);

        using var catalogResponse = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, catalogResponse.StatusCode);
        var catalog = await ReadAsync<PlanList>(catalogResponse);
        Assert.IsTrue(catalog.IsPartial);
        Assert.IsTrue(catalog.Plans.Any(p => p.Handle == PlanHandle));

        using var enrollment = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, enrollment.StatusCode);
        var pages = Enumerable.Range(1, 10).Select(n => n.ToString()).ToArray();
        CollectionAssert.AreEqual(pages.Concat(pages).ToArray(), CatalogPages(provider));
        AssertCatalogOnly(provider);
    }

    [TestMethod]
    public async Task CompleteCatalogRejectsAnOtherwiseEligibleProductFromAnotherFamilyWithoutWrites()
    {
        using var provider = new BillingProvider { IncludeForeignProduct = true };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory);

        using var catalogResponse = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, catalogResponse.StatusCode);
        var catalog = await ReadAsync<PlanList>(catalogResponse);
        Assert.IsFalse(catalog.IsPartial);
        Assert.AreEqual(PlanHandle, catalog.Plans.Single().Handle);

        using var enrollment = await EnrollAsync(client, ForeignPlan);
        Assert.AreEqual(HttpStatusCode.NotFound, enrollment.StatusCode);
        CollectionAssert.AreEqual(new[] { "1", "2", "1", "2" }, CatalogPages(provider));
        AssertCatalogOnly(provider);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentEnrollmentDoesNotResendAnInFlightCreate(bool blockCustomerCreate)
    {
        var blockedPath = blockCustomerCreate ? Customers : Subscriptions;
        using var provider = new BillingProvider { BlockCreateAt = blockedPath };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var first = EnrollAsync(client, ct: timeout.Token);
        try
        {
            await provider.CreateEntered.WaitAsync(timeout.Token);
            using var concurrent = await EnrollAsync(client, ct: timeout.Token);
            Assert.AreEqual(HttpStatusCode.Accepted, concurrent.StatusCode);
            Assert.AreEqual(new Enrollment("pending", null), await ReadAsync<Enrollment>(concurrent));
            var expectedWrites = blockCustomerCreate ? new[] { Customers } : new[] { Customers, Subscriptions };
            CollectionAssert.AreEqual(expectedWrites, CreatePaths(provider));
        }
        finally
        {
            provider.ReleaseCreate();
        }

        using var completed = await first;
        Assert.AreEqual(HttpStatusCode.Created, completed.StatusCode);
        Assert.AreEqual(SubscriptionId, (await ReadAsync<Enrollment>(completed)).Subscription?.Id);
        AssertOneCreateEach(provider);
    }

    private static async Task<HttpClient> SignInAsync(BillingFactory factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
        Assert.IsTrue(factory.Services.GetRequiredService<IHostEnvironment>().IsDevelopment());
        using var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username = ShopperEmail, password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(login.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client, string handle = PlanHandle,
        CancellationToken ct = default) => client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle }, ct);

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) where T : class
        => await response.Content.ReadFromJsonAsync<T>() ?? throw new AssertFailedException($"Missing {typeof(T).Name} response.");

    private static void AssertLookupReferences(ProviderCall[] calls, string path, string? reference)
    {
        Assert.IsFalse(string.IsNullOrWhiteSpace(reference));
        CollectionAssert.AreEqual(new[] { reference, reference }, calls.Where(c => c.Path == path)
            .Select(c => c.Query("reference")).ToArray());
    }

    private static string[] CatalogPages(BillingProvider provider) => provider.Calls.Where(c => c.Path == FamilyProducts)
        .Select(c => c.Query("page")).ToArray();

    private static void AssertCatalogOnly(BillingProvider provider) =>
        Assert.IsTrue(provider.Calls.All(c => c.Method == "GET" && c.Path is Site or FamilyProducts),
            "The provider must receive only catalog reads when enrollment cannot be authorized.");

    private static string[] CreatePaths(BillingProvider provider) =>
        provider.Calls.Where(c => c.Method == "POST").Select(c => c.Path).ToArray();

    private static void AssertOneCreateEach(BillingProvider provider) =>
        CollectionAssert.AreEqual(new[] { Customers, Subscriptions }, CreatePaths(provider));

    private sealed class BillingFactory(BillingProvider provider) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Minimal hosting consumes these settings before builder.Build().
            builder.UseEnvironment(Environments.Development).ConfigureHostConfiguration(config =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Jwt:SigningKey"] = "fake-signing-key-for-subscription-integration-tests-only",
                    ["Maxio:ApiKey"] = ApiKey,
                    ["Maxio:Subdomain"] = Subdomain,
                    ["Maxio:ProductFamilyHandle"] = FamilyHandle,
                    ["Maxio:BaseUrl"] = ProviderOrigin + Prefix
                }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
        {
            // The app's default InMemory database names can share stores across factories.
            var databaseRoot = new InMemoryDatabaseRoot();
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("Catalog", databaseRoot));
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("Identity", databaseRoot));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => provider);
        });
    }

    private sealed record ProviderCall(string Method, Uri Uri, JsonElement Body)
    {
        public string Path => Uri.UnescapeDataString(Uri.AbsolutePath);
        public string Query(string key) => QueryHelpers.ParseQuery(Uri.Query)[key].ToString();
    }

    // The stub implements only the SDK's wire protocol; the application still owns JWT, claims and reconciliation.
    private sealed class BillingProvider : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _createEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customerReference;
        private string? _subscriptionReference;

        public ConcurrentQueue<ProviderCall> Calls { get; } = new();
        public bool DropCreateResponses { get; init; }
        public bool CatalogNeverEndsWithinCap { get; init; }
        public bool IncludeForeignProduct { get; init; }
        public string? BlockCreateAt { get; init; }
        public string SubscriptionState { get; set; } = "trialing";
        public Task CreateEntered => _createEntered.Task;
        public void ReleaseCreate() => _releaseCreate.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
            var call = new ProviderCall(request.Method.Method, request.RequestUri!, body);
            Calls.Enqueue(call);
            Assert.AreEqual(ProviderOrigin, call.Uri.GetLeftPart(UriPartial.Authority));
            Assert.IsTrue(request.Headers.Authorization is { Scheme: "Basic" } auth &&
                auth.Parameter == Convert.ToBase64String(Encoding.ASCII.GetBytes(ApiKey + ":x")),
                "The SDK must send the stub's Basic credentials.");

            if (call.Method == "POST" && call.Path == BlockCreateAt)
            {
                _createEntered.TrySetResult(true);
                await _releaseCreate.Task.WaitAsync(ct);
            }

            var customerReference = Volatile.Read(ref _customerReference);
            var subscriptionReference = Volatile.Read(ref _subscriptionReference);
            var response = (call.Method, call.Path) switch
            {
                ("GET", Site) => Json(new
                {
                    site = new { id = 11, subdomain = Subdomain, currency = "USD", test = true, relationship_invoicing_enabled = true }
                }),
                ("GET", FamilyProducts) => ReadCatalog(int.Parse(call.Query("page"))),
                ("GET", CustomerLookup) => customerReference is not null && call.Query("reference") == customerReference
                    ? Json(Customer(customerReference)) : new HttpResponseMessage(HttpStatusCode.NotFound),
                ("POST", Customers) => CommitCustomer(body.GetProperty("customer").GetProperty("reference").GetString()!),
                ("GET", SubscriptionLookup) => subscriptionReference is not null && call.Query("reference") == subscriptionReference
                    ? Json(Subscription(subscriptionReference, customerReference)) : new HttpResponseMessage(HttpStatusCode.NotFound),
                ("POST", Subscriptions) => CommitSubscription(body.GetProperty("subscription").GetProperty("reference").GetString()!, customerReference),
                ("GET", Subscriptions) when call.Query("customer_id") == CustomerId.ToString() =>
                    Json(subscriptionReference is not null && call.Query("page") == "1"
                        ? new[] { Subscription(subscriptionReference, customerReference) } : Array.Empty<object>()),
                _ => throw new AssertFailedException($"Unexpected provider request: {call.Method} {call.Path}")
            };
            response.RequestMessage = request;
            return response;
        }

        private HttpResponseMessage ReadCatalog(int page) => page switch
        {
            1 when IncludeForeignProduct => Json(new[] { new { product = Product() },
                new { product = Product(2, ForeignPlan, "foreign-family") } }),
            1 => Json(new[] { new { product = Product() } }),
            <= 10 when CatalogNeverEndsWithinCap => Json(new[] { new { product = Product(page, $"extra-plan-{page}") } }),
            _ => Json(Array.Empty<object>())
        };

        private HttpResponseMessage CommitCustomer(string reference)
        {
            Volatile.Write(ref _customerReference, reference);
            if (DropCreateResponses) throw new HttpRequestException("Connection dropped after customer commit.");
            return Json(Customer(reference), HttpStatusCode.Created);
        }

        private HttpResponseMessage CommitSubscription(string reference, string? customerReference)
        {
            Volatile.Write(ref _subscriptionReference, reference);
            if (DropCreateResponses) throw new HttpRequestException("Connection dropped after subscription commit.");
            return Json(Subscription(reference, customerReference), HttpStatusCode.Created);
        }

        private static object Customer(string reference) => new { customer = new { id = CustomerId, reference } };

        private object Subscription(string reference, string? customerReference) => new
        {
            subscription = new
            {
                id = SubscriptionId, reference, customer = new { id = CustomerId, reference = customerReference },
                product = Product(), product_price_in_cents = 2700, currency = "USD", state = SubscriptionState,
                current_period_ends_at = BillingDate, next_assessment_at = AssessmentDate
            }
        };

        private static object Product(int id = 1, string handle = PlanHandle, string family = FamilyHandle) => new
        {
            id, handle, name = "Basic", price_in_cents = 2900, interval = 1, interval_unit = "month",
            require_credit_card = false, product_family = new { handle = family }
        };

        private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(payload) };
    }
}
