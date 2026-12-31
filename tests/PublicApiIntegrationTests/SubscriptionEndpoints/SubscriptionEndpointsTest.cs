using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services
                .AddHttpClient(nameof(MaxioAdvancedBillingClient))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    /// <summary>A shopper of their own for each test, so no claim or token is shared between tests.</summary>
    private async Task<HttpClient> SignedInClientAsync()
    {
        const string password = "Pass@word1";
        var email = $"subscriber-{Guid.NewGuid():N}@example.com";
        using (var scope = _application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email }, password);
            Assert.IsTrue(created.Succeeded);
        }

        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        var authentication = await client.PostAsJsonAsync("api/authenticate", new { username = email, password });
        var token = (await authentication.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle = "pro") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsTheFamilysPlansWithoutArchivedOnes()
    {
        var client = await SignedInClientAsync();

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "basic", "pro" }, response!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29m, response.Plans[0].Price);
        Assert.IsFalse(response.Truncated);
        StringAssert.Contains(_maxio.Requests[0].Uri.AbsoluteUri, "/product_families/handle%3Atest-family/products.json");
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = await SignedInClientAsync();

        var first = await Subscribe(client);
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsTrue(created!.Created);
        Assert.AreEqual("pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.SubscriptionId, mine!.Subscriptions.Single().SubscriptionId);

        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        var sent = _maxio.Requests.Single(r => r.Uri.AbsolutePath == "/subscriptions.json").Body!;
        StringAssert.Contains(sent, "\"product_handle\":\"pro\"");
        StringAssert.Contains(sent, "\"customer_id\":501");
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ShowsNoSubscriptionsForAShopperUnknownToMaxio()
    {
        var client = await SignedInClientAsync();

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, mine!.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task RejectsAPlanThatIsNotOfferedBeforeWritingAnything()
    {
        var client = await SignedInClientAsync();

        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "retired")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, " ")).StatusCode);
        Assert.IsFalse(_maxio.Requests.Any(r => r.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task PassesOnWhyMaxioRefused()
    {
        _maxio.CreateSubscriptionResponse = (HttpStatusCode.UnprocessableEntity, """{"errors":["No can do."]}""");
        var client = await SignedInClientAsync();

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No can do.");
    }

    [TestMethod]
    public async Task ReportsAnUnknownOutcomeAndNeverResendsTheCreate()
    {
        _maxio.DropSubscriptionCreate = true;
        var client = await SignedInClientAsync();

        var first = await Subscribe(client);
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        // Looked for by reference before giving up.
        Assert.IsTrue(_maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json") >= 1);
    }

    [TestMethod]
    public async Task DoesNotResendACreateOnAServerError()
    {
        _maxio.CreateSubscriptionResponse = (HttpStatusCode.ServiceUnavailable, "{}");
        var client = await SignedInClientAsync();

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task HidesProviderDetailsWhenOurCredentialsAreRefused()
    {
        _maxio.FailEverythingWith = HttpStatusCode.Unauthorized;
        var client = await SignedInClientAsync();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(text, "Subscription billing is currently unavailable.");
        Assert.IsFalse(text.Contains("maxio.invalid"));
    }

    [TestMethod]
    public void RefusesToStartWithoutAnApiKey()
    {
        using var application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = " " })));

        var exception = Assert.ThrowsException<OptionsValidationException>(() => application.CreateClient());

        StringAssert.Contains(exception.Message, "Maxio:ApiKey");
    }
}
