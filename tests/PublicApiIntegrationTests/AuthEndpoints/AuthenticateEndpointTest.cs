using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.AuthEndpoints;

[TestClass]
public class AuthenticateEndpoint
{
    [TestMethod]
    [DataRow("demouser@microsoft.com", AuthorizationConstants.DEFAULT_PASSWORD, true)]
    [DataRow("demouser@microsoft.com", "badpassword", false)]
    [DataRow("baduser@microsoft.com", "badpassword", false)]
    public async Task ReturnsExpectedResultGivenCredentials(string testUsername, string testPassword, bool expectedResult)
    {
        var request = new AuthenticateRequest()
        {
            Username = testUsername,
            Password = testPassword
        };
        var jsonContent = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        var response = await ProgramTest.NewClient.PostAsync("api/authenticate", jsonContent);
        response.EnsureSuccessStatusCode();
        var stringResponse = await response.Content.ReadAsStringAsync();
        var model = stringResponse.FromJson<AuthenticateResponse>();

        Assert.AreEqual(expectedResult, model!.Result);
    }

    [TestMethod]
    public async Task IssuedTokenContainsUserIdAndAuthenticatesForAuthorization()
    {
        const string userName = "demouser@microsoft.com";
        var login = new AuthenticateRequest { Username = userName, Password = AuthorizationConstants.DEFAULT_PASSWORD };
        var client = ProgramTest.NewClient;
        var response = await client.PostAsync("api/authenticate", new StringContent(JsonSerializer.Serialize(login), Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadAsStringAsync()).FromJson<AuthenticateResponse>();
        Assert.IsTrue(result!.Result);
        Assert.IsFalse(string.IsNullOrEmpty(result.Token));

        var principal = new JwtSecurityTokenHandler().ValidateToken(result.Token, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = ProgramTest.SigningKey.SigningKey,
            ValidateIssuer = false,
            ValidateAudience = false
        }, out _);
        using var scope = ProgramTest.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(userName);
        Assert.IsNotNull(user);
        Assert.AreEqual(user.Id, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.AreEqual(userName, principal.Identity!.Name);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
        var forbidden = await client.PostAsync("api/catalog-items", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode, $"{forbidden.RequestMessage?.RequestUri} {forbidden.Headers.WwwAuthenticate}");
    }
}
