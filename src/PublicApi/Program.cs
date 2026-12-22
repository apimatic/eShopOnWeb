using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using BlazorShared;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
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
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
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

// ---- Maxio Advanced Billing (subscription billing) ----
var maxioSection = builder.Configuration.GetSection(MaxioOptions.CONFIG_NAME);
builder.Services.Configure<MaxioOptions>(maxioSection);

// Credential fail-fast: refuse to start rather than discover a missing or blank setting as an
// AuthSchemeException on the first billing call. The SDK's own environment-variable fallbacks
// (MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME/PASSWORD) are deliberately left unset — this
// integration assigns credentials in code from the bound configuration, and a code-set value
// always wins. The messages name the missing key and never echo a value.
var maxioSettings = maxioSection.Get<MaxioOptions>() ?? new MaxioOptions();
if (string.IsNullOrWhiteSpace(maxioSettings.ApiKey))
{
    throw new InvalidOperationException(
        "Maxio:ApiKey is not configured. Set it via user-secrets, environment variable, or your secret store before starting the app.");
}
if (string.IsNullOrWhiteSpace(maxioSettings.Subdomain) && string.IsNullOrWhiteSpace(maxioSettings.BaseUrl))
{
    throw new InvalidOperationException(
        "Maxio:Subdomain (or the Maxio:BaseUrl override) is not configured. Set one via user-secrets, environment variable, or your secret store before starting the app.");
}
if (string.IsNullOrWhiteSpace(maxioSettings.ProductFamilyHandle))
{
    throw new InvalidOperationException(
        "Maxio:ProductFamilyHandle is not configured. Set it via user-secrets, environment variable, or your secret store before starting the app.");
}

// The SDK client is a singleton over its own named HttpClient (infinite HttpClient timeout —
// MaxioCallRunner bounds each whole call with its 60 s budget). The options object is built once
// at first resolve and captured, so a rotated API key takes effect on process restart.
builder.Services.AddMaxioAdvancedBillingClient(clientOptions =>
    {
        // HTTP Basic: the username is the Maxio Chargify API key; the password is the scheme's
        // documented constant "x" — both halves are required, and a blank half is misconfigured.
        clientOptions.BasicAuth = new BasicAuthCredentials { Username = maxioSettings.ApiKey, Password = "x" };
        clientOptions.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(maxioSettings.BaseUrl))
        {
            // Verbatim base-address override (Production server group): used as-is instead of
            // deriving the address from the subdomain.
            clientOptions.Server.Production.Us.BaseUrl = maxioSettings.BaseUrl;
        }
        else
        {
            clientOptions.Server.Production.Us.Site = maxioSettings.Subdomain;
        }
        // Per-attempt bound; the whole-call budget lives in MaxioCallRunner.
        clientOptions.Timeout = TimeSpan.FromSeconds(15);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        // The SDK client is a singleton with an infinite handler lifetime, so the factory's
        // handler rotation never applies — recycle pooled connections on a timer instead.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<MaxioCallRunner>();
builder.Services.AddScoped<ISubscriptionUserContext, SubscriptionUserContext>();
builder.Services.AddScoped<MaxioPlanService>();
builder.Services.AddScoped<MaxioCustomerService>();
builder.Services.AddScoped<MaxioSubscriptionService>();

var configSection = builder.Configuration.GetRequiredSection(BaseUrlConfiguration.CONFIG_NAME);
builder.Services.Configure<BaseUrlConfiguration>(configSection);
var baseUrlConfig = configSection.Get<BaseUrlConfiguration>();

builder.Services.AddMemoryCache();

var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
builder.Services.AddAuthentication(config =>
{
    config.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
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

public partial class Program { }
