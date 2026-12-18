using BlazorOrchestrator.Web.Components;
using BlazorOrchestrator.Web.Data;
using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using BlazorOrchestrator.Web.Services.Community;
using BlazorOrchestrator.Web.Services.Mcp;
using BlazorDataOrchestrator.Core;
using BlazorDataOrchestrator.Core.Configuration;
using BlazorDataOrchestrator.Core.Services;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Radzen;
using System.Data;

var builder = WebApplication.CreateBuilder(args);

// Add Aspire service defaults (health checks, resilience, OpenTelemetry)
builder.AddServiceDefaults();

// Add Azure clients using local connection strings from appsettings.json
builder.AddAzureBlobServiceClient("blobs");
builder.AddAzureTableServiceClient("tables");
builder.AddAzureQueueServiceClient("queues");

// Add authentication with cookie scheme
var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
})
    .AddCookie(options =>
    {
        options.LoginPath = "/account/login";
        options.LogoutPath = "/account/logout";
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

        // API callers get status codes rather than an HTML login redirect.
        options.Events.OnRedirectToLogin = context => RedirectOrStatus(context, StatusCodes.Status401Unauthorized, context.RedirectUri);
        // There is no access-denied page, so signed-in users without the role go back to the login page with a message.
        options.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context, StatusCodes.Status403Forbidden,
            "/account/login?error=" + Uri.EscapeDataString("You do not have permission to view that page."));

        static Task RedirectOrStatus(RedirectContext<CookieAuthenticationOptions> context, int statusCode, string redirectUri)
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = statusCode;
            }
            else
            {
                context.Response.Redirect(redirectUri);
            }
            return Task.CompletedTask;
        }
    });

// Always register external schemes with placeholder credentials.
// Real credentials are injected dynamically by ExternalAuthOptionsStore.
authBuilder.AddMicrosoftAccount("Microsoft", options =>
{
    options.ClientId = "not-configured";
    options.ClientSecret = "not-configured";
});
authBuilder.AddGoogle("Google", options =>
{
    options.ClientId = "not-configured";
    options.ClientSecret = "not-configured";
});

builder.Services.AddAuthorization(options =>
{
    // NOTE: Do NOT use FallbackPolicy with Blazor Server interactive mode.
    // FallbackPolicy applies to ALL endpoints including the /_blazor SignalR hub,
    // which blocks unauthenticated users from establishing the circuit — breaking
    // interactivity on [AllowAnonymous] pages (e.g., install wizard, login).
    // Component-level auth is handled by AuthorizeRouteView in Routes.razor.

    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("Authenticated", policy => policy.RequireRole("Admin", "ViewOnly"));
});
builder.Services.AddCascadingAuthenticationState();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    // The job code editor returns the whole file over JS interop (switching files, Save & Compile,
    // AI Assistant). The 32 KB SignalR default drops the circuit for any job larger than that.
    .AddHubOptions(options => options.MaximumReceiveMessageSize = 1024 * 1024);

// Check if a database connection string is available
var connectionString = builder.Configuration.GetConnectionString("blazororchestratordb");
var hasDatabaseConnection = !string.IsNullOrWhiteSpace(connectionString);

if (hasDatabaseConnection)
{
    // Use standard EF Core registration with connection string from appsettings.json
    // This ensures the project uses its own connection string, not one passed from Aspire
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
    {
        options.UseSqlServer(connectionString);
    });

    // Register IDbConnection using the local connection string from appsettings.json
    builder.Services.AddScoped<IDbConnection>(sp =>
    {
        // Use the connection string from local appsettings.json
        return new SqlConnection(connectionString);
    });

    // Run the database initialization script at startup
    builder.Services.AddHostedService(sp => new BackgroundInitializer(sp));
}
else
{
    // No database configured - register a placeholder DbContext that will fail gracefully
    // The Install Wizard will guide the user to configure the database
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
    {
        // Use an in-memory placeholder - actual connection will be configured via Install Wizard
        options.UseSqlServer("Server=localhost;Database=placeholder;Integrated Security=false;TrustServerCertificate=true;");
    });

    // Register IDbConnection that returns null - services should handle this gracefully
    builder.Services.AddScoped<IDbConnection>(sp => null!);
}

// Register authentication service
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<WizardTokenService>();

// Register external authentication services
// NOTE: AuthenticationSettings is created as an instance so its flags can be
// populated during the pre-build external-auth configuration block below and
// observed by the registered singleton at runtime.
var authenticationSettings = new AuthenticationSettings();
builder.Services.AddSingleton(authenticationSettings);
builder.Services.AddSingleton<ExternalAuthOptionsStore>();
builder.Services.AddSingleton<IPostConfigureOptions<MicrosoftAccountOptions>>(sp => sp.GetRequiredService<ExternalAuthOptionsStore>());
builder.Services.AddSingleton<IPostConfigureOptions<GoogleOptions>>(sp => sp.GetRequiredService<ExternalAuthOptionsStore>());
builder.Services.AddScoped<AuthenticationSettingsService>();
builder.Services.AddScoped<ExternalLoginService>();
builder.Services.AddScoped<AllowedUserService>();

// Register custom services
builder.Services.AddScoped<ProjectCreatorService>();
builder.Services.AddScoped<JobService>();
builder.Services.AddScoped<JobGroupService>();
builder.Services.AddScoped<JobQueueService>();
builder.Services.AddScoped<WebhookService>();

// Add controllers for webhook API
builder.Services.AddControllers();

// Register LLM Build Error Resolution services (in-memory stores — no external database)
builder.Services.AddSingleton<BuildErrorStore>();
builder.Services.AddSingleton<FixAttemptStore>();
builder.Services.AddSingleton<ContextGatherer>();
builder.Services.AddSingleton<PromptBuilder>();
builder.Services.AddSingleton<RootCauseClassifier>();
builder.Services.AddSingleton<BuildTelemetryReader>();
builder.Services.AddSingleton<LlmFixOrchestrator>(sp =>
{
    var orchestrator = new LlmFixOrchestrator(
        sp.GetRequiredService<BuildErrorStore>(),
        sp.GetRequiredService<FixAttemptStore>(),
        sp.GetRequiredService<ContextGatherer>(),
        sp.GetRequiredService<PromptBuilder>(),
        sp.GetRequiredService<RootCauseClassifier>(),
        sp.GetRequiredService<ILogger<LlmFixOrchestrator>>());
    orchestrator.SolutionRootPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..");
    return orchestrator;
});

// Register Settings service (uses Azure Table Storage)
builder.Services.AddScoped<SettingsService>(sp =>
{
    var tableServiceClient = sp.GetRequiredService<TableServiceClient>();
    return new SettingsService(tableServiceClient);
});

// Register settings and display services
builder.Services.AddScoped<AppSettingsService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IWebHostEnvironment>();
    var settingsService = sp.GetRequiredService<SettingsService>();
    return new AppSettingsService(configuration, environment, settingsService);
});
builder.Services.AddScoped<BlazorOrchestrator.Web.Services.TimeDisplayService>();
builder.Services.AddScoped<WizardStateService>();
builder.Services.AddSingleton(_ => new EnvironmentConnectionStrings());
builder.Services.AddScoped<IAdminRoleMigrationMarker>(sp => new SettingsAdminRoleMigrationMarker(sp.GetRequiredService<SettingsService>()));

// Register AI Settings service (uses Azure Table Storage)
builder.Services.AddScoped<AISettingsService>(sp =>
{
    var tableServiceClient = sp.GetRequiredService<TableServiceClient>();
    return new AISettingsService(tableServiceClient);
});

// Register AI model catalogs (live provider model listings)
builder.Services.AddHttpClient(BlazorDataOrchestrator.Core.Services.ModelCatalog.HttpModelCatalogBase.HttpClientName);
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.IAIModelCatalog, BlazorDataOrchestrator.Core.Services.ModelCatalog.OpenAIModelCatalog>();
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.IAIModelCatalog, BlazorDataOrchestrator.Core.Services.ModelCatalog.AzureOpenAIModelCatalog>();
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.IAIModelCatalog, BlazorDataOrchestrator.Core.Services.ModelCatalog.AzureAIFoundryModelCatalog>();
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.IAIModelCatalog, BlazorDataOrchestrator.Core.Services.ModelCatalog.AnthropicModelCatalog>();
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.IAIModelCatalog, BlazorDataOrchestrator.Core.Services.ModelCatalog.GoogleAIModelCatalog>();
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.ModelCatalog.AIProviderRegistry>();

// Verifies an AI provider configuration with a single minimal prompt.
builder.Services.AddScoped<AIConnectionTester>();

// Register AI Model Cache service (fetches and caches provider models in Azure Table Storage)
builder.Services.AddScoped<AIModelCacheService>(sp =>
{
    var tableServiceClient = sp.GetRequiredService<TableServiceClient>();
    var registry = sp.GetRequiredService<BlazorDataOrchestrator.Core.Services.ModelCatalog.AIProviderRegistry>();
    var logger = sp.GetRequiredService<ILogger<AIModelCacheService>>();
    return new AIModelCacheService(tableServiceClient, registry, logger);
});

// Register AI Chat services
builder.Services.AddSingleton<IInstructionsProvider>(sp =>
    new SkillInstructionsProvider(
        typeof(Program).Assembly,
        sp.GetService<ILogger<SkillInstructionsProvider>>()));
builder.Services.AddScoped<BlazorDataOrchestrator.Core.Services.IAIChatService, CodeAssistantChatService>();

// Register Core services (JobManager, JobStorageService, PackageProcessorService, CodeExecutorService)
builder.Services.AddScoped<JobStorageService>(sp =>
{
    var blobServiceClient = sp.GetRequiredService<BlobServiceClient>();
    return new JobStorageService(blobServiceClient);
});

builder.Services.AddScoped<PackageProcessorService>(sp =>
{
    var storageService = sp.GetRequiredService<JobStorageService>();
    return new PackageProcessorService(storageService);
});

builder.Services.AddScoped<CodeExecutorService>(sp =>
{
    var packageProcessor = sp.GetRequiredService<PackageProcessorService>();
    return new CodeExecutorService(packageProcessor);
});

builder.Services.AddSingleton<IReservedConnectionStringProvider, ConfigurationReservedConnectionStringProvider>();

builder.Services.AddScoped<JobManager>(sp =>
{
    var reserved = sp.GetRequiredService<IReservedConnectionStringProvider>().Get();
    var blobServiceClient = sp.GetRequiredService<BlobServiceClient>();
    var queueServiceClient = sp.GetRequiredService<QueueServiceClient>();
    var tableServiceClient = sp.GetRequiredService<TableServiceClient>();
    var config = sp.GetRequiredService<IConfiguration>();

    return new JobManager(reserved.BlazorOrchestratorDb, blobServiceClient, queueServiceClient, tableServiceClient, reserved)
    {
        KeepPackageHistory = config.GetValue("PackageHistory:Enabled", true),
        MaxPackageVersionsPerJob = config.GetValue("PackageHistory:MaxVersionsPerJob", 20)
    };
});

// Register code editor services
builder.Services.AddSingleton<EditorFileStorageService>();
builder.Services.AddScoped<JobCodeEditorService>();
builder.Services.AddScoped<CodeChangeLogService>();

// Register CSharpCompilationService (uses Core NuGetResolverService for dotnet restore-based resolution)
builder.Services.AddScoped<CSharpCompilationService>();

builder.Services.AddScoped<PythonValidationService>();
builder.Services.AddScoped<WebNuGetPackageService>();

builder.Services.AddRadzenComponents();

// ---------------------------------------------------------------- Community Jobs Library
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();
builder.Services.Configure<CommunityOptions>(builder.Configuration.GetSection(CommunityOptions.SectionName));

builder.Services.AddScoped<ICommunitySettingsService, CommunitySettingsService>();
builder.Services.AddScoped<ICommunityUserContext, CommunityUserContext>();
builder.Services.AddScoped<CommunityTokenStore>();
builder.Services.AddScoped<ICommunityAuthService, CommunityAuthService>();
builder.Services.AddTransient<CommunityAuthDelegatingHandler>();
builder.Services.AddScoped<ICommunityImportService, CommunityImportService>();
builder.Services.AddScoped<CommunitySignInCoordinator>();

builder.Services.AddHttpClient(CommunityAuthService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient(CommunityImportService.DownloadHttpClientName, client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
});

builder.Services.AddHttpClient<ICommunityClient, CommunityClient>(CommunityClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
}).AddHttpMessageHandler<CommunityAuthDelegatingHandler>();

builder.Services.AddHostedService<InstallationHeartbeatService>();

// MCP client layer used by the AI code assistant
builder.Services.AddHttpClient(McpHttpClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddScoped<IMcpCredentialProvider, McpCredentialProvider>();
builder.Services.AddScoped<IMcpClient, McpHttpClient>();
builder.Services.AddScoped<IMcpClientRegistry, McpClientRegistry>();
builder.Services.AddScoped<McpToolBridge>();
builder.Services.AddScoped<IExternalToolProvider>(sp => sp.GetRequiredService<McpToolBridge>());

builder.Services.AddSingleton<ISystemStatusService, SystemStatusService>();
builder.Services.AddSingleton<InstallMarkerService>();

var app = builder.Build();

// Load initial external-auth settings and prime the dynamic options store.
// Startup should continue even if external auth settings cannot be loaded.
try
{
    using var startupScope = app.Services.CreateScope();
    var authSettingsService = startupScope.ServiceProvider.GetRequiredService<AuthenticationSettingsService>();
    var externalAuthStore = startupScope.ServiceProvider.GetRequiredService<ExternalAuthOptionsStore>();
    var startupAuthSettings = startupScope.ServiceProvider.GetRequiredService<AuthenticationSettings>();
    var microsoftConfig = await authSettingsService.GetMicrosoftConfigAsync();
    var googleConfig = await authSettingsService.GetGoogleConfigAsync();

    externalAuthStore.UpdateMicrosoft(microsoftConfig);
    externalAuthStore.UpdateGoogle(googleConfig);
    startupAuthSettings.Refresh(microsoftConfig.IsFullyConfigured, googleConfig.IsFullyConfigured);
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex, "Could not load external authentication settings at startup. External authentication will be unavailable until credentials are configured in the admin panel.");
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

// External providers return to callback paths such as /signin-google. Authentication
// must process those requests before the setup gate redirects application traffic.
app.UseAuthentication();

// Redirect to /setup if system is not configured (no DB, no users)
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    // Static assets are endpoints now (MapStaticAssets), so the setup page's CSS/JS must bypass the gate.
    var isStaticAsset = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.StaticAssets.StaticAssetDescriptor>() != null;
    if (!SetupGate.IsExempt(path, isStaticAsset))
    {
        var systemStatus = context.RequestServices.GetRequiredService<ISystemStatusService>();
        if (!await systemStatus.IsConfiguredAsync())
        {
            context.Response.Redirect("/setup");
            return;
        }

        if (await systemStatus.NeedsUpgradeAsync())
        {
            context.Response.Redirect("/setup");
            return;
        }
    }
    await next();
});

app.UseAuthorization();

app.UseAntiforgery();

app.MapStaticAssets();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Map webhook API controllers
app.MapControllers();

app.MapDefaultEndpoints();

app.Run();

// Make the Program class available for tests
public partial class Program { }

public class BackgroundInitializer : BackgroundService
{
    private const string StoredPackagesBlankedSettingKey = "StoredPackagesReservedBlanked";

    private readonly IServiceProvider _sp;
    private readonly ILogger<BackgroundInitializer> _logger;
    private readonly IConfiguration _configuration;

    public BackgroundInitializer(IServiceProvider sp)
    {
        _sp = sp;
        _logger = sp.GetRequiredService<ILogger<BackgroundInitializer>>();
        _configuration = sp.GetRequiredService<IConfiguration>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Delay slightly to ensure SQL container is ready (Aspire wait-for helps, but this is defensive)
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

            // Resolve SettingsService so the baseline SchemaVersion row is seeded on first
            // install. Without this, the SchemaVersion row is never written on the automatic
            // startup path and Home.razor falls back to the code version default.
            using (var initScope = _sp.CreateScope())
            {
                var settingsService = initScope.ServiceProvider.GetRequiredService<SettingsService>();
                await DatabaseInitializer.EnsureDatabaseAsync(_configuration, _logger, settingsService: settingsService, currentVersion: ApplicationVersion.Current);
            }

            // Ensure the Admin role exists and that at least one enabled user is assigned to it.
            // Bootstraps the new Allowed Users administration screen.
            try
            {
                using var scope = _sp.CreateScope();
                var allowedUsers = scope.ServiceProvider.GetRequiredService<AllowedUserService>();
                var marker = scope.ServiceProvider.GetRequiredService<IAdminRoleMigrationMarker>();

                // Legacy promotion needs the marker to be absent AND a database that predates roles
                // (BootstrapAdminRoleAsync checks that). If the marker cannot be read, IsCompletedAsync
                // throws and nothing is promoted (fail closed).
                var migrationCompleted = await marker.IsCompletedAsync(stoppingToken);
                var hasAdmin = await allowedUsers.BootstrapAdminRoleAsync(allowLegacyPromotion: !migrationCompleted, stoppingToken);
                if (hasAdmin && !migrationCompleted)
                {
                    await marker.MarkCompletedAsync(stoppingToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Admin role bootstrap skipped.");
            }

            // One-time cleanup: packages stored before SEC-001 carried live host connection strings.
            try
            {
                using var scope = _sp.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
                if (await settings.GetAsync(StoredPackagesBlankedSettingKey) == null)
                {
                    var jobManager = scope.ServiceProvider.GetRequiredService<JobManager>();
                    var rewritten = await jobManager.BlankReservedConnectionStringsInStoredPackagesAsync(stoppingToken);
                    await settings.SetAsync(StoredPackagesBlankedSettingKey, DateTime.UtcNow.ToString("O"),
                        "Stored job packages were rewritten with blank reserved connection strings");
                    _logger.LogInformation("Blanked reserved connection strings in {Count} stored job package(s).", rewritten);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not blank reserved connection strings in stored job packages; will retry on next start.");
            }
        }
        catch (Exception ex)
        {
            // Don't let database initialization failure crash the app
            // The Home.razor page will detect the issue and show the install wizard
            _logger.LogWarning(ex, "Database initialization skipped - will be handled by install wizard.");
        }
    }
}
