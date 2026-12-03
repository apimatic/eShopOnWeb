using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioTests
{
    // Placeholders, not credentials: the HTTP seam below answers, nothing leaves the process.
    private static Dictionary<string, string?> Config(string? baseUrl = null) => new()
    {
        ["Mindbody:ApiKey"] = "test-key",
        ["Mindbody:SiteId"] = "12345",
        ["Mindbody:Username"] = "test-user",
        ["Mindbody:Password"] = "test-pass",
        ["Mindbody:BaseUrl"] = baseUrl,
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static ServiceProvider Build(StubHandler handler, string? baseUrl = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Config(baseUrl)).Build();
        var databaseName = "studio-" + Guid.NewGuid(); // one store shared by every scope
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddStudio(configuration);
        services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [TestMethod]
    public void StartupRefusesMissingSettingsNamingTheKeys()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "  ",
            ["Mindbody:SiteId"] = "12345",
        }).Build();

        var ex = Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddStudio(configuration));

        StringAssert.Contains(ex.Message, "Mindbody:ApiKey");
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("12345"));
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatimAndApiKeyOnlyCallsCarryNoUserToken()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"SessionTypes":[],"PaginationResponse":{"TotalResults":0}}"""));
        using var provider = Build(handler, "http://sandbox.invalid:8080/custom");

        await provider.GetRequiredService<MindbodyGateway>().GetSessionTypesAsync(false, CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.IsTrue(request.RequestUri!.ToString().StartsWith("http://sandbox.invalid:8080/custom/"), request.RequestUri.ToString());
        Assert.IsTrue(request.Headers.Contains("API-Key"));
        Assert.AreEqual("12345", request.Headers.GetValues("siteId").Single());
        Assert.IsFalse(request.Headers.Contains("authorization"));
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsSentOnceAndReportedAsUnknownNotFailed()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
            {
                return Json(HttpStatusCode.OK, """{"AccessToken":"t","TokenType":"Bearer","Expires":"2099-01-01T00:00:00Z"}""");
            }

            throw new HttpRequestException("connection reset");
        });
        using var provider = Build(handler, "http://sandbox.invalid");

        await Assert.ThrowsExceptionAsync<MindbodyUnknownOutcomeException>(() =>
            provider.GetRequiredService<MindbodyGateway>().AddClientToClassAsync("100", 5, CancellationToken.None));

        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass")));
    }

    [TestMethod]
    public async Task AStudioRefusalOfACallerRequestIsAFourXxWithTheStudiosReason()
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
                ? Json(HttpStatusCode.OK, """{"AccessToken":"t","TokenType":"Bearer","Expires":"2099-01-01T00:00:00Z"}""")
                : Json(HttpStatusCode.BadRequest, """{"Error":{"Message":"Class is full","Code":"ClassFull"}}"""));
        using var provider = Build(handler, "http://sandbox.invalid");

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() =>
            provider.GetRequiredService<MindbodyGateway>().AddClientToClassAsync("100", 5, CancellationToken.None));

        Assert.AreEqual(422, ex.Status);
        StringAssert.Contains(ex.Reason, "Class is full");
    }

    [TestMethod]
    public async Task TwoCallersClaimingTheSameWriteOnlyOneProceedsAndTheOtherGetsItsResult()
    {
        using var provider = Build(new StubHandler(_ => Json(HttpStatusCode.OK, "{}")));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        using var firstScope = provider.CreateScope();
        var first = await firstScope.ServiceProvider.GetRequiredService<StudioClaimStore>()
            .AcquireAsync("class:100:5", StudioClaimKind.Class, "OWNER", c => c.ClassId = 5, deadline, CancellationToken.None);
        Assert.AreEqual(AcquireOutcome.Won, first.Outcome);

        using var secondScope = provider.CreateScope();
        var secondTask = secondScope.ServiceProvider.GetRequiredService<StudioClaimStore>()
            .AcquireAsync("class:100:5", StudioClaimKind.Class, "OWNER", c => c.ClassId = 5, deadline, CancellationToken.None);

        await Task.Delay(600);
        Assert.IsFalse(secondTask.IsCompleted, "the second caller must wait for the first claim to settle");

        await firstScope.ServiceProvider.GetRequiredService<StudioClaimStore>()
            .SettleAsync(first.Claim, StudioClaimState.Done, c => c.MindbodyVisitId = 77);

        var second = await secondTask;
        Assert.AreEqual(AcquireOutcome.Settled, second.Outcome);
        Assert.AreEqual(first.Claim.PublicId, second.Claim.PublicId);
        Assert.AreEqual(77, second.Claim.MindbodyVisitId);
    }

    [TestMethod]
    public async Task ARefusedClaimIsReleasedSoTheNextRequestMakesTheCall()
    {
        using var provider = Build(new StubHandler(_ => Json(HttpStatusCode.OK, "{}")));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<StudioClaimStore>();

        var first = await store.AcquireAsync("class:100:6", StudioClaimKind.Class, "OWNER", _ => { }, deadline, CancellationToken.None);
        await store.SettleAsync(first.Claim, StudioClaimState.Released);

        var again = await store.AcquireAsync("class:100:6", StudioClaimKind.Class, "OWNER", _ => { }, deadline, CancellationToken.None);
        Assert.AreEqual(AcquireOutcome.Won, again.Outcome);
    }

    [TestMethod]
    public async Task StudioEndpointsRequireAuthenticationAndTheAdminOnesTheAdministratorRole()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);

        var user = new HttpRequestMessage(HttpMethod.Get, "api/studio/admin/trainers");
        user.Headers.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.SendAsync(user)).StatusCode);
    }
}
