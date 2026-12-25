using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using BlazorShared;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Logging;
using Microsoft.eShopWeb.PublicApi;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MinimalApi.Endpoint.Configurations.Extensions;
using MinimalApi.Endpoint.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpoints();

// Use to force loading of appsettings.json of test project
builder.Configuration.AddConfigurationFile("appsettings.test.json");
builder.Logging.AddConsole();

Microsoft.eShopWeb.Infrastructure.Dependencies.ConfigureServices(builder.Configuration, builder.Services);

builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
        .AddEntityFrameworkStores<AppIdentityDbContext>()
        .AddDefaultTokenProviders();

builder.Services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
builder.Services.AddScoped(typeof(IReadRepository<>), typeof(EfRepository<>));
builder.Services.Configure<CatalogSettings>(builder.Configuration);
var catalogSettings = builder.Configuration.Get<CatalogSettings>() ?? new CatalogSettings();
builder.Services.AddSingleton<IUriComposer>(new UriComposer(catalogSettings));
builder.Services.AddScoped(typeof(IAppLogger<>), typeof(LoggerAdapter<>));
builder.Services.AddScoped<ITokenClaimsService, IdentityTokenClaimService>();

var configSection = builder.Configuration.GetRequiredSection(BaseUrlConfiguration.CONFIG_NAME);
builder.Services.Configure<BaseUrlConfiguration>(configSection);
var baseUrlConfig = configSection.Get<BaseUrlConfiguration>();

builder.Services.AddMemoryCache();

var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
builder.Services.AddAuthentication(config =>
{
    config.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
    config.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    config.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(config =>
{
    config.RequireHttpsMetadata = false;
    config.SaveToken = true;
    config.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

const string CORS_POLICY = "CorsPolicy";
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: CORS_POLICY,
        corsPolicyBuilder =>
        {
            corsPolicyBuilder.WithOrigins(baseUrlConfig!.WebBase.Replace("host.docker.internal", "localhost").TrimEnd('/'));
            corsPolicyBuilder.AllowAnyMethod();
            corsPolicyBuilder.AllowAnyHeader();
        });
});

builder.Services.AddControllers();
builder.Services.AddAutoMapper(typeof(MappingProfile).Assembly);
builder.Configuration.AddEnvironmentVariables();

// The sandbox supplies these conventional environment variable names. Map them only when
// the corresponding Maxio configuration value is absent so app configuration and user-secrets
// remain usable for local development and deployments.
var maxioConfiguration = new Dictionary<string, string?>();
AddMaxioEnvironmentFallback("MAXIO_API_KEY", "Maxio:ApiKey");
AddMaxioEnvironmentFallback("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
AddMaxioEnvironmentFallback("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");
builder.Configuration.AddInMemoryCollection(maxioConfiguration);

var maxioSettings = builder.Configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()
    ?? new MaxioSettings();
ValidateMaxioSettings(maxioSettings);
var maxioEnvironment = ResolveMaxioEnvironment(Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"));

builder.Services.AddSingleton(maxioSettings);
builder.Services.AddMaxioAdvancedBillingClient(options =>
    {
        options.Environment = maxioEnvironment;
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = maxioSettings.ApiKey,
            Password = "x"
        };
        options.Timeout = TimeSpan.FromSeconds(5);
        options.Retry = new RetryOptions { MaxRetries = 1 };
        options.Logging = new LoggingOptions { LogRequestBody = false };

        if (maxioSettings.BaseUrl is not null)
        {
            if (maxioEnvironment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.BaseUrl = maxioSettings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.BaseUrl = maxioSettings.BaseUrl;
            }
        }
        else if (maxioEnvironment == ServerEnvironment.Eu)
        {
            options.Server.Production.Eu.Site = maxioSettings.Subdomain;
        }
        else
        {
            options.Server.Production.Us.Site = maxioSettings.Subdomain;
        }
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuthenticatedShopperResolver>();
builder.Services.AddScoped<SubscriptionBillingService>();
builder.Services.AddScoped<SubscriptionEndpointServices>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });
    c.EnableAnnotations();
    c.SchemaFilter<CustomSchemaFilters>();
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = @"JWT Authorization header using the Bearer scheme. \r\n\r\n 
                      Enter 'Bearer' [space] and then your token in the text input below.
                      \r\n\r\nExample: 'Bearer 12345abcdef'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement()
            {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            },
                            Scheme = "oauth2",
                            Name = "Bearer",
                            In = ParameterLocation.Header,

                        },
                        new List<string>()
                    }
            });
});

var app = builder.Build();

app.Logger.LogInformation("PublicApi App created...");

app.Logger.LogInformation("Seeding Database...");

using (var scope = app.Services.CreateScope())
{
    var scopedProvider = scope.ServiceProvider;
    try
    {
        var catalogContext = scopedProvider.GetRequiredService<CatalogContext>();
        await CatalogContextSeed.SeedAsync(catalogContext, app.Logger);

        var userManager = scopedProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scopedProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var identityContext = scopedProvider.GetRequiredService<AppIdentityDbContext>();
        await AppIdentityDbContextSeed.SeedAsync(identityContext, userManager, roleManager);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "An error occurred seeding the DB.");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseMiddleware<ExceptionMiddleware>();

app.UseHttpsRedirection();

app.UseRouting();

app.UseCors(CORS_POLICY);

app.UseAuthentication();
app.UseAuthorization();

// Enable middleware to serve generated Swagger as a JSON endpoint.
app.UseSwagger();

// Enable middleware to serve swagger-ui (HTML, JS, CSS, etc.), 
// specifying the Swagger JSON endpoint.
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "My API V1");
});

app.MapControllers();
app.MapEndpoints();

app.Logger.LogInformation("LAUNCHING PublicApi");
app.Run();

void AddMaxioEnvironmentFallback(string environmentName, string configurationKey)
{
    if (string.IsNullOrWhiteSpace(builder.Configuration[configurationKey])
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentName)))
    {
        maxioConfiguration[configurationKey] = Environment.GetEnvironmentVariable(environmentName);
    }
}

static void ValidateMaxioSettings(MaxioSettings settings)
{
    if (string.IsNullOrWhiteSpace(settings.ApiKey)
        || string.IsNullOrWhiteSpace(settings.Subdomain)
        || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
    {
        throw new InvalidOperationException(
            "Configure Maxio:ApiKey, Maxio:Subdomain, and Maxio:ProductFamilyHandle through configuration or the documented environment variables.");
    }

    if (settings.BaseUrl is not null
        && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps))
    {
        throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL when configured.");
    }
}

static ServerEnvironment ResolveMaxioEnvironment(string? environment)
{
    if (string.IsNullOrWhiteSpace(environment)
        || string.Equals(environment.Trim(), "us", StringComparison.OrdinalIgnoreCase))
    {
        return ServerEnvironment.Us;
    }

    if (string.Equals(environment.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
    {
        return ServerEnvironment.Eu;
    }

    throw new InvalidOperationException("MAXIO_ENVIRONMENT must be either US or EU.");
}

public partial class Program { }
