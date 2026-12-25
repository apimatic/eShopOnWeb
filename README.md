# Microsoft eShopOnWeb ASP.NET Core Reference Application

> eShop sample applications have been updated and moved to https://github.com/dotnet/eShop. Active development will continue there. We also recommend the [Reliable Web App](https://learn.microsoft.com/azure/architecture/web-apps/guides/reliable-web-app/overview) patterns guidance for building web apps with enterprise app patterns.


> A new community supported version of eShopOnWeb can be found at https://github.com/NimblePros/eShopOnWeb

Sample ASP.NET Core reference application, powered by Microsoft, demonstrating a single-process (monolithic) application architecture and deployment model. If you're new to .NET development, read the [Getting Started for Beginners](https://github.com/dotnet-architecture/eShopOnWeb/wiki/Getting-Started-for-Beginners) guide.

A list of Frequently Asked Questions about this repository can be found [here](https://github.com/dotnet-architecture/eShopOnWeb/wiki/Frequently-Asked-Questions).

## Overview Video

[Steve "ardalis" Smith](https://twitter.com/ardalis) recorded [a live stream providing an overview of the eShopOnWeb reference app](https://www.youtube.com/watch?v=vRZ8ucGac8M&ab_channel=Ardalis) in October 2020. 

## eBook

This reference application is meant to support the free .PDF download ebook: [Architecting Modern Web Applications with ASP.NET Core and Azure](https://aka.ms/webappebook), updated to **ASP.NET Core 8.0**. [Also available in ePub/mobi formats](https://dotnet.microsoft.com/learn/web/aspnet-architecture).

You can also read the book in online pages at the .NET docs here: 
https://docs.microsoft.com/dotnet/architecture/modern-web-apps-azure/

[<img src="https://dotnet.microsoft.com/blob-assets/images/e-books/aspnet.png" height="300" />](https://dotnet.microsoft.com/learn/web/aspnet-architecture)

The **eShopOnWeb** sample is related to the [eShopOnContainers](https://github.com/dotnet/eShopOnContainers) sample application which, in that case, focuses on a microservices/containers-based application architecture. However, **eShopOnWeb** is much simpler in regards to its current functionality and focuses on traditional Web Application Development with a single deployment.

The goal for this sample is to demonstrate some of the principles and patterns described in the [eBook](https://aka.ms/webappebook). It is not meant to be an eCommerce reference application, and as such it does not implement many features that would be obvious and/or essential to a real eCommerce application.

## Subscription billing (PublicApi)

Subscription billing is separate from the basket/order flow. Maxio Advanced Billing is the billing system of record. Plans and subscriptions are read from Maxio; local SQL claims prevent concurrent duplicate customer/subscription writes and help reconcile uncertain responses.

**Billing terms:** signup uses manual invoicing, not a card. It creates a real amount due; it does **not** mean the invoice was paid. The plan response discloses these terms and subscription creation requires `acceptInvoice: true`. Returned subscription state, balance, collection method and next billing date are provider values; do not infer payment from subscription state.

### Local sandbox setup

1. Install the Maxio Advanced Billing plugin and the .NET 10 SDK (the app targets .NET 8). The generated SDK is referenced from the plugin, not copied into this repository. The default project reference expects the plugin in the `marketplace/plugins/maxio-advanced-billing` directory next to the repository. If it lives elsewhere, set the MSBuild property `MaxioSdkProjectPath` to the full path of the plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` for restore/build/run. Every developer and CI machine needs that SDK source.
2. Set sandbox environment variables `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY`. Never put their values in the repository. The API maps these to `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`. Alternatively supply those section keys with .NET user-secrets or a production secret store. `Maxio:BaseUrl` is optional; if configured it overrides the SDK base address. Use an HTTPS URL (loopback HTTP is allowed for tests). In Development, writes are refused unless Maxio reports that the site is a test site.
3. For a fresh **local-only** setup, load these settings and generate a JWT signing key into user-secrets (this replaces any existing JWT key and invalidates old tokens):

   ```bash
   python - <<'PY'
   import json, os, secrets, subprocess
   values = {
       'Maxio:ApiKey': os.environ['MAXIO_API_KEY'],
       'Maxio:Subdomain': os.environ['MAXIO_SITE_SUBDOMAIN'],
       'Maxio:ProductFamilyHandle': os.environ['MAXIO_DEFAULT_PRODUCT_FAMILY'],
       'Authentication:Jwt:SigningKey': secrets.token_urlsafe(48),
       'Authentication:Jwt:Issuer': 'eshop-local',
       'Authentication:Jwt:Audience': 'eshop-public-api',
   }
   subprocess.run(['dotnet', 'user-secrets', 'set', '--project', 'src/PublicApi/PublicApi.csproj'],
                  input=json.dumps(values), text=True, check=True)
   PY
   ```

   Configure the same JWT keys in the Web host if it must issue tokens accepted by PublicApi. Production must use a securely generated shared signing key and matching issuer/audience from a secret store; old sample-key tokens no longer work. Development-only sample accounts must never be used in production. Existing deployments must remove any previously seeded sample accounts themselves.
4. From the repository root, start only PublicApi, using a port in your assigned block:

   ```bash
   export ASPNETCORE_ENVIRONMENT=Development UseOnlyInMemoryDatabase=true DOTNET_ROLL_FORWARD=Major
   dotnet dev-certs https --check --trust
   dotnet run --project src/PublicApi --no-launch-profile --urls "https://localhost:$((APP_PORT_BLOCK_BASE+3))"
   ```

   In-memory storage is **for sandbox demonstrations only**. It loses Identity IDs and billing claims on restart, so it cannot prevent duplicate subscriptions across restarts. Production requires the existing shared SQL Server catalog and Identity databases and the catalog migration `AddBillingClaims`; do not run the in-memory mode for real billing.
5. In another terminal, authenticate to PublicApi and keep the token in memory (the development sample password is `Pass@word1`):

   ```bash
   API="https://localhost:$((APP_PORT_BLOCK_BASE+3))"
   TOKEN=$(curl -sS "$API/api/authenticate" -H 'Content-Type: application/json' \
     -d '{"username":"demouser@microsoft.com","password":"Pass@word1"}' | python -c 'import json,sys; print(json.load(sys.stdin)["token"])')
   curl -sS "$API/api/subscription-plans" -H "Authorization: Bearer $TOKEN"
   curl -sS "$API/api/subscriptions" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
     -d '{"productHandle":"eshop-pro","firstName":"Demo","lastName":"Shopper","acceptInvoice":true}'
   curl -sS "$API/api/my-subscriptions" -H "Authorization: Bearer $TOKEN"
   ```

   Substitute a handle returned by the plan endpoint. Repeating the same request for the same user and plan returns the existing subscription; repurchase after cancellation and multiple subscriptions to the same plan are not supported. `202`/`pending` means the provider outcome is not yet known. The recovery worker re-reads Maxio; it never blindly repeats a write. An unresolved claim may require operator investigation. List responses expose `isPartial` and `nextPage` when more results remain. Operators can inspect unresolved rows in the catalog database with `SELECT Kind, State, CreatedAt, Reference FROM BillingClaims WHERE State <> 'Complete' ORDER BY CreatedAt`; do not delete or retry a claim until its provider outcome is resolved.

> ### VERSIONS
> #### The `main` branch is currently running ASP.NET Core 8.0.
> #### Older versions are tagged.

## Topics (eBook TOC)

- Introduction
- Characteristics of Modern Web Applications
- Choosing Between Traditional Web Apps and SPAs
- Architectural Principles
- Common Web Application Architectures
- Common Client Side Technologies
- Developing ASP.NET Core MVC Apps
- Working with Data in ASP.NET Core Apps
- Testing ASP.NET Core MVC Apps
- Development Process for Azure-Hosted ASP.NET Core Apps
- Azure Hosting Recommendations for ASP.NET Core Web Apps

## Running the sample using Azd template

The store's home page should look like this:

![eShopOnWeb home page screenshot](https://user-images.githubusercontent.com/782127/88414268-92d83a00-cdaa-11ea-9b4c-db67d95be039.png)

The Azure Developer CLI (`azd`) is a developer-centric command-line interface (CLI) tool for creating Azure applications.

You need to install it before running and deploying with Azure Developer CLI.

### Windows

```powershell
powershell -ex AllSigned -c "Invoke-RestMethod 'https://aka.ms/install-azd.ps1' | Invoke-Expression"
```

### Linux/MacOS

```
curl -fsSL https://aka.ms/install-azd.sh | bash
```

And you can also install with package managers, like winget, choco, and brew. For more details, you can follow the documentation: https://aka.ms/azure-dev/install.

After logging in with the following command, you will be able to use the azd cli to quickly provision and deploy the application.

```
azd auth login
```

Then, execute the `azd init` command to initialize the environment.
```
azd init -t dotnet-architecture/eShopOnWeb 
```

Run `azd up` to provision all the resources to Azure and deploy the code to those resources.
```
azd up 
```

According to the prompt, enter an `env name`, and select `subscription` and `location`, these are the necessary parameters when you create resources. Wait a moment for the resource deployment to complete, click the web endpoint and you will see the home page.

**Notes:**
1. Considering security, we store its related data (id, password) in the **Azure Key Vault** when we create the database, and obtain it from the Key Vault when we use it. This is different from directly deploying applications locally.
2. The resource group name created in azure portal will be **rg-{env name}**.

You can also run the sample directly locally (See below).

## Running the sample locally
Most of the site's functionality works with just the web application running. However, the site's Admin page relies on Blazor WebAssembly running in the browser, and it must communicate with the server using the site's PublicApi web application. You'll need to also run this project. You can configure Visual Studio to start multiple projects, or just go to the PublicApi folder in a terminal window and run `dotnet run` from there. After that from the Web folder you should run `dotnet run --launch-profile Web`. Now you should be able to browse to `https://localhost:5001/`. The admin part in Blazor is accessible to `https://localhost:5001/admin`  

Note that if you use this approach, you'll need to stop the application manually in order to build the solution (otherwise you'll get file locking errors).

After cloning or downloading the sample you must setup your database. 
To use the sample with a persistent database, you will need to run its Entity Framework Core migrations before you will be able to run the app.

You can also run the samples in Docker (see below).

### Configuring the sample to use SQL Server

1. By default, the project uses a real database. If you want an in memory database, you can add in the `appsettings.json` file in the Web folder

    ```json
   {
       "UseOnlyInMemoryDatabase": true
   }
    ```

1. Ensure your connection strings in `appsettings.json` point to a local SQL Server instance.
1. Ensure the tool EF was already installed. You can find some help [here](https://docs.microsoft.com/ef/core/miscellaneous/cli/dotnet)

    ```
    dotnet tool update --global dotnet-ef
    ```

1. Open a command prompt in the Web folder and execute the following commands:

    ```
    dotnet restore
    dotnet tool restore
    dotnet ef database update -c catalogcontext -p ../Infrastructure/Infrastructure.csproj -s Web.csproj
    dotnet ef database update -c appidentitydbcontext -p ../Infrastructure/Infrastructure.csproj -s Web.csproj
    ```

    These commands will create two separate databases, one for the store's catalog data and shopping cart information, and one for the app's user credentials and identity data.

1. Run the application.

    The first time you run the application, it will seed both databases with data such that you should see products in the store, and you should be able to log in using the demouser@microsoft.com account.

    Note: If you need to create migrations, you can use these commands:

    ```
    -- create migration (from Web folder CLI)
    dotnet ef migrations add InitialModel --context catalogcontext -p ../Infrastructure/Infrastructure.csproj -s Web.csproj -o Data/Migrations

    dotnet ef migrations add InitialIdentityModel --context appidentitydbcontext -p ../Infrastructure/Infrastructure.csproj -s Web.csproj -o Identity/Migrations
    ```

## Running the sample in the dev container

This project includes a `.devcontainer` folder with a [dev container configuration](https://containers.dev/), which lets you use a container as a full-featured dev environment.

You can use the dev container to build and run the app without needing to install any of its tools locally! You can work in GitHub Codespaces or the VS Code Dev Containers extension.

Learn more about using the dev container in its [readme](/.devcontainer/devcontainerreadme.md).

## Running the sample using Docker

You can run the Web sample by running these commands from the root folder (where the .sln file is located):

```
docker-compose build
docker-compose up
```

You should be able to make requests to localhost:5106 for the Web project, and localhost:5200 for the Public API project once these commands complete. If you have any problems, especially with login, try from a new guest or incognito browser instance.

You can also run the applications by using the instructions located in their `Dockerfile` file in the root of each project. Again, run these commands from the root of the solution (where the .sln file is located).

## Community Extensions

We have some great contributions from the community, and while these aren't maintained by Microsoft we still want to highlight them.

[eShopOnWeb VB.NET](https://github.com/VBAndCs/eShopOnWeb_VB.NET) by Mohammad Hamdy Ghanem

[FShopOnWeb](https://github.com/NitroDevs/FShopOnWeb) An F# take on eShopOnWeb by Sean G. Wright and Kyle McMaster
