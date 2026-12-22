using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Maxio;

public class MaxioConfigurationExtensionsTests : IDisposable
{
    private const string ApiKeyVariable = "MAXIO_API_KEY";
    private const string SubdomainVariable = "MAXIO_SITE_SUBDOMAIN";
    private const string FamilyVariable = "MAXIO_DEFAULT_PRODUCT_FAMILY";
    private const string EnvironmentVariable = "MAXIO_ENVIRONMENT";

    private readonly string? _savedApiKey = Environment.GetEnvironmentVariable(ApiKeyVariable);
    private readonly string? _savedSubdomain = Environment.GetEnvironmentVariable(SubdomainVariable);
    private readonly string? _savedFamily = Environment.GetEnvironmentVariable(FamilyVariable);
    private readonly string? _savedEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);

    public void Dispose()
    {
        Restore(ApiKeyVariable, _savedApiKey);
        Restore(SubdomainVariable, _savedSubdomain);
        Restore(FamilyVariable, _savedFamily);
        Restore(EnvironmentVariable, _savedEnvironment);
    }

    private static void Restore(string name, string? value) => Environment.SetEnvironmentVariable(name, value);

    private static IConfigurationManager BuildConfiguration(params (string Key, string Value)[] values)
    {
        // ConfigurationManager is what WebApplicationBuilder.Configuration exposes at runtime.
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(
            values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)));
        return configuration;
    }

    [Fact]
    public void MapsEnvironmentVariablesOntoMaxioSection()
    {
        Environment.SetEnvironmentVariable(ApiKeyVariable, "env-key");
        Environment.SetEnvironmentVariable(SubdomainVariable, "env-site");
        Environment.SetEnvironmentVariable(FamilyVariable, "env-family");
        Environment.SetEnvironmentVariable(EnvironmentVariable, "EU");

        var configuration = BuildConfiguration();
        configuration.ApplyMaxioEnvironmentVariableOverrides();

        Assert.Equal("env-key", configuration["Maxio:ApiKey"]);
        Assert.Equal("env-site", configuration["Maxio:Subdomain"]);
        Assert.Equal("env-family", configuration["Maxio:ProductFamilyHandle"]);
        Assert.Equal("EU", configuration["Maxio:Environment"]);
    }

    [Fact]
    public void ExplicitlyConfiguredValueWinsOverEnvironmentVariable()
    {
        Environment.SetEnvironmentVariable(ApiKeyVariable, "env-key");

        var configuration = BuildConfiguration(("Maxio:ApiKey", "configured-key"));
        configuration.ApplyMaxioEnvironmentVariableOverrides();

        Assert.Equal("configured-key", configuration["Maxio:ApiKey"]);
    }
}