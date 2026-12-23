using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.TestSupport.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.FunctionalTests.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Hosts the real PublicApi with its Maxio HTTP traffic routed to an in-memory <see cref="FakeMaxioApi"/>, so
/// the whole pipeline (JWT auth, endpoints, service, typed client, resilience handler) runs without a network.
/// </summary>
public class SubscriptionApiFactory : WebApplicationFactory<CreateSubscriptionEndpoint>
{
    public const string DemoUser = "demouser@microsoft.com";
    public const string AdminUser = "admin@microsoft.com";

    public FakeMaxioApi Maxio { get; } = new();

    /// <summary>The <c>Maxio:*</c> settings the host starts with; a test class may change them before first use.</summary>
    public Dictionary<string, string?> MaxioSettings { get; } = new()
    {
        ["Maxio:ApiKey"] = FakeMaxioApi.ApiKey,
        ["Maxio:BaseUrl"] = FakeMaxioApi.BaseUrl,
        ["Maxio:ProductFamilyHandle"] = FakeMaxioApi.FamilyHandle,
        ["Maxio:Subdomain"] = ""
    };

    public SubscriptionApiFactory()
    {
        // The API redirects http to https. A redirected request loses its Authorization header, so tests talk
        // https from the start instead of depending on whether the environment makes the redirect kick in.
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    public HttpClient CreateClientFor(string userName)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(userName));
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("UseOnlyInMemoryDatabase", "true");
        foreach (var setting in MaxioSettings)
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        builder.ConfigureTestServices(services =>
            services.Configure<HttpClientFactoryOptions>(nameof(IMaxioClient), options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = Maxio)));
    }

    private static string CreateToken(string userName)
    {
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }
}
