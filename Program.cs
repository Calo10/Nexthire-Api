using nexthire_api.Billing.Metering;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Nexa.Billing.Client;
using nexthire_api.Billing;
using nexthire_api.Data;
using nexthire_api.Options;
using nexthire_api.Repositories;
using nexthire_api.Security;
using nexthire_api.Repositories.Sourcing;
using nexthire_api.Services;
using nexthire_api.Services.Sourcing;
using nexthire_api.Swagger;
using nexthire_api.WorkflowAutomation;
using nexthire_api.WorkflowAutomation.Conversations;
using nexthire_api.WorkflowAutomation.Documents;
using nexthire_api.WorkflowAutomation.Providers;
using nexthire_api.WorkflowAutomation.Repositories;
using Nexa.WorkflowAutomation.Contracts.Events;
using Nexa.WorkflowAutomation.Contracts.Persistence;
using Nexa.WorkflowAutomation.DependencyInjection;
using Nexa.WorkflowAutomation.Enums;
using WorkflowProviderEmail = Nexa.WorkflowAutomation.Contracts.Providers.IEmailService;
using WorkflowProviderDocument = Nexa.WorkflowAutomation.Contracts.Providers.IDocumentService;
using WorkflowProviderSignature = Nexa.WorkflowAutomation.Contracts.Providers.ISignatureService;
using WorkflowProviderCalendar = Nexa.WorkflowAutomation.Contracts.Providers.ICalendarService;
using WorkflowProviderWhatsApp = Nexa.WorkflowAutomation.Contracts.Providers.IWhatsAppService;
using WorkflowProviderCall = Nexa.WorkflowAutomation.Contracts.Providers.ICallService;
using WorkflowProviderAI = Nexa.WorkflowAutomation.Contracts.Providers.IAIService;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsDevelopment())
{
    builder.Configuration.AddJsonFile(
        "appsettings.Development.local.json",
        optional: true,
        reloadOnChange: true);
}

// Add services to the container.
// BackgroundWorkers:Enabled (default true) lets operators run an instance that serves HTTP only, e.g. a local diagnostic run
// against a shared development database, without scheduled agents, report jobs or workflow resumes processing real data.
var backgroundWorkersEnabled = builder.Configuration.GetValue("BackgroundWorkers:Enabled", true);
builder.Services.AddControllers(o => o.Filters.Add<BillingDeniedExceptionFilter>());
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo 
    { 
        Title = "NextHire API", 
        Version = "v1",
        Description = "Backend API for NextHire - A hiring platform with Magic Link authentication via Nexa Identity Provider",
        Contact = new OpenApiContact
        {
            Name = "NextHire API Support",
            Email = "support@nexthire.com"
        },
        License = new OpenApiLicense
        {
            Name = "MIT License"
        }
    });
    
    // Include XML comments for better documentation
    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
    
    // Add JWT authentication to Swagger
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token.\n\nExample: \"Bearer 12345abcdef\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer",
        BearerFormat = "JWT"
    });
    
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
    
    // Enable annotations for better Swagger documentation
    c.EnableAnnotations();
    
    // Use fully qualified names to avoid conflicts
    c.CustomSchemaIds(type => type.FullName);

    // Explicit /api/tasks examples (so Swagger Example Value matches API shape)
    c.OperationFilter<TasksOperationExamples>();
    c.SchemaFilter<TasksSchemaExamples>();
});

// Configure JWT Authentication
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? throw new InvalidOperationException("Jwt:Issuer is not configured");
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? throw new InvalidOperationException("Jwt:Audience is not configured");
var jwtSigningKey = builder.Configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is not configured");
var jwtSigningKeyBytes = Encoding.UTF8.GetBytes(jwtSigningKey);
var jwtSymmetricKey = new SymmetricSecurityKey(jwtSigningKeyBytes);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtIssuer,
        ValidAudience = jwtAudience,
        // Always validate against our HS256 symmetric key (even if the incoming token has a 'kid')
        IssuerSigningKey = jwtSymmetricKey,
        IssuerSigningKeyResolver = (token, securityToken, kid, validationParameters) =>
            new[] { jwtSymmetricKey },
        ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
        ClockSkew = TimeSpan.Zero
    };
    
    // Add minimal logging for authentication failures
    options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

            var authHeader = context.Request.Headers.Authorization.ToString();
            var hasAuthHeader = !string.IsNullOrWhiteSpace(authHeader);
            var hasBearer = hasAuthHeader && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

            // Do NOT log the token. Log only presence/shape to debug 401s safely.
            var token = hasBearer ? authHeader["Bearer ".Length..].Trim() : string.Empty;
            var tokenLength = token.Length;
            var tokenSegments = tokenLength > 0 ? token.Count(c => c == '.') + 1 : 0;

            string? alg = null;
            string? kid = null;
            string? iss = null;
            string? aud = null;
            if (tokenSegments >= 2)
            {
                try
                {
                    var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token);
                    alg = jwt.Header.Alg;
                    kid = jwt.Header.Kid;
                    iss = jwt.Issuer;
                    aud = jwt.Audiences.FirstOrDefault();
                }
                catch
                {
                    // ignore parse failures; we'll still log shape info
                }
            }

            logger.LogInformation(
                "JWT message received. HasAuthHeader: {HasAuthHeader}, HasBearer: {HasBearer}, TokenLength: {TokenLength}, TokenSegments: {TokenSegments}, Alg: {Alg}, Kid: {Kid}, Iss: {Iss}, Aud: {Aud}",
                hasAuthHeader, hasBearer, tokenLength, tokenSegments, alg, kid, iss, aud);

            // Helpful clarity: Nexa-issued tokens should never be used to call NextHire protected endpoints.
            if (string.Equals(iss, "NexaApi", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(aud, "NexaApi", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Received Nexa token on NextHire endpoint; expected NextHire JWT. Call /api/auth/consume first (or use NextHire accessToken from login/consume).");
            }

            return Task.CompletedTask;
        },
        OnAuthenticationFailed = context =>
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
            var hasToken = !string.IsNullOrEmpty(context.Request.Headers["Authorization"].ToString());
            logger.LogWarning("JWT authentication failed. HasToken: {HasToken}, Error: {Error}", 
                hasToken, context.Exception.Message);
            return Task.CompletedTask;
        },
        OnChallenge = async context =>
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
            var hasToken = !string.IsNullOrEmpty(context.Request.Headers["Authorization"].ToString());
            logger.LogWarning("JWT challenge triggered. HasToken: {HasToken}, Error: {Error}, ErrorDescription: {ErrorDescription}", 
                hasToken, context.Error, context.ErrorDescription);
            await ApplyCorsPolicyAsync(context.HttpContext, "AllowFrontend");
        }
    };
});

// Configure Authorization - No default requirement (endpoints decide individually)
builder.Services.AddAuthorization(options =>
{
    // FallbackPolicy is null - endpoints must explicitly use [Authorize] or [AllowAnonymous]
});

// Add custom services
builder.Services.AddScoped<IOrgUserService, OrgUserService>();
builder.Services.AddScoped<IOrgMembershipAuthorizationService, OrgMembershipAuthorizationService>();
builder.Services.AddScoped<IOrganizationSettingsService, OrganizationSettingsService>();
builder.Services.AddScoped<IPipelineStageSettingsService, PipelineStageSettingsService>();
builder.Services.AddScoped<IOrgProvisioningService, OrgProvisioningService>();
builder.Services.AddScoped<IAdminAccountService, AdminAccountService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<INexaAccessTokenResolver, NexaAccessTokenResolver>();
builder.Services.AddScoped<IJobService, JobService>();
builder.Services.AddScoped<IJobBotQuestionService, JobBotQuestionService>();
builder.Services.AddScoped<ICandidateService, CandidateService>();
builder.Services.AddScoped<IAiAgentService, AiAgentService>();
builder.Services.AddScoped<IRoleService, RoleService>();
builder.Services.AddScoped<IEmployeeService, EmployeeService>();
builder.Services.AddScoped<IHrDocumentService, HrDocumentService>();
builder.Services.AddScoped<IOrganizationService, OrganizationService>();
builder.Services.AddScoped<IHrReportsService, HrReportsService>();
if (backgroundWorkersEnabled) builder.Services.AddHostedService<ReportScheduleHostedService>();
builder.Services.AddScoped<IOnboardingService, OnboardingService>();
builder.Services.AddScoped<IOffboardingService, OffboardingService>();
builder.Services.AddSingleton<IOnboardingNotificationService, OnboardingNotificationService>();
builder.Services.AddSingleton<IOffboardingNotificationService, OffboardingNotificationService>();
builder.Services.AddScoped<ITeamService, TeamService>();
builder.Services.AddScoped<IApplicationsService, ApplicationsService>();
builder.Services.AddScoped<IDocumentService, DocumentService>();
builder.Services.AddScoped<IResumeDocumentsUploader, ResumeDocumentsUploader>();
builder.Services.AddScoped<ITwilioOrgCredentialsResolver, TwilioOrgCredentialsResolver>();
builder.Services.AddScoped<IWhatsAppTwilioMediaService, WhatsAppTwilioMediaService>();
builder.Services.AddScoped<IWhatsAppApplyResumeService, WhatsAppApplyResumeService>();
builder.Services.AddScoped<IWhatsAppInboundService, WhatsAppInboundService>();
builder.Services.AddScoped<IWhatsAppAiService, WhatsAppAiService>();

// DB connection factory (SQL Server)
builder.Services.AddSingleton<IDbConnectionFactory, SqlConnectionFactory>();

// Nexa Billing (Phase 3): client + enforcement. Mode comes from BillingEnforcement:Mode (default Disabled).
builder.Services.Configure<BillingEnforcementOptions>(builder.Configuration.GetSection(BillingEnforcementOptions.SectionName));
builder.Services.AddSingleton<ICorrelationIdAccessor, HttpCorrelationIdAccessor>();
builder.Services.AddNexaBillingClient(builder.Configuration);
builder.Services.AddSingleton<ICapacityLock, SqlCapacityLock>();
builder.Services.AddScoped<ICapacityCounter, SqlCapacityCounter>();
builder.Services.AddScoped<IBillingGuard, BillingGuard>();
builder.Services.AddScoped<BillingReconciliationService>();
// Phase 4: centralized metering of paid executions (AI tokens, emails, WhatsApp, workflow executions).
builder.Services.Configure<MeteringOptions>(builder.Configuration.GetSection(MeteringOptions.SectionName));
builder.Services.AddSingleton<IMeteringStore, SqlMeteringStore>();
builder.Services.AddScoped<nexthire_api.Billing.ITrialStarter, nexthire_api.Billing.TrialStarter>();
builder.Services.AddScoped<nexthire_api.Billing.Account.INexaCustomerBilling, nexthire_api.Billing.Account.NexaCustomerBilling>();
builder.Services.AddSingleton<nexthire_api.Billing.Account.IAiUsageBreakdown, nexthire_api.Billing.Account.SqlAiUsageBreakdown>();
builder.Services.AddSingleton<IChatInvoker, AzureOpenAiChatInvoker>();
builder.Services.AddScoped<IMeteredChatClient, MeteredChatClient>();
builder.Services.AddScoped<IConsumptionMeter, ConsumptionMeter>();
builder.Services.AddScoped<IMessageOutcomeReader, MessengerOutcomeReader>();
builder.Services.AddScoped<UsageReconciler>();
if (backgroundWorkersEnabled) builder.Services.AddHostedService<UsageReconcilerHostedService>();

builder.Services.AddScoped<IDashboardRepository, DashboardRepository>();
builder.Services.AddScoped<IJobRepository, JobRepository>();
builder.Services.AddScoped<IJobBotQuestionRepository, JobBotQuestionRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<ICandidateRepository, CandidateRepository>();
builder.Services.AddScoped<IEmployeeRepository, EmployeeRepository>();
builder.Services.AddScoped<IHrDocumentRepository, HrDocumentRepository>();
builder.Services.AddScoped<IOrganizationRepository, OrganizationRepository>();
builder.Services.AddScoped<IHrReportsRepository, HrReportsRepository>();
builder.Services.AddScoped<IOnboardingRepository, OnboardingRepository>();
builder.Services.AddScoped<IOffboardingRepository, OffboardingRepository>();
builder.Services.AddScoped<IPublicCandidateLinkRepository, PublicCandidateLinkRepository>();
builder.Services.AddScoped<IOrgAgentRepository, OrgAgentRepository>();
builder.Services.AddScoped<IAgentChatRepository, AgentChatRepository>();
builder.Services.AddScoped<ITokenUsageRepository, TokenUsageRepository>();
if (backgroundWorkersEnabled) builder.Services.AddHostedService<AriaScheduleHostedService>();
builder.Services.AddScoped<IRoleRepository, RoleRepository>();
builder.Services.AddScoped<ITeamRepository, TeamRepository>();
builder.Services.AddScoped<INexaTokenRepository, NexaTokenRepository>();
builder.Services.AddScoped<ITasksRepository, TasksRepository>();
builder.Services.AddScoped<INotesRepository, NotesRepository>();
builder.Services.AddScoped<IApplicationsRepository, ApplicationsRepository>();
builder.Services.AddScoped<IPipelineRepository, PipelineRepository>();
builder.Services.AddScoped<ITemplatesRepository, TemplatesRepository>();
builder.Services.AddScoped<IOrganizationSettingsRepository, OrganizationSettingsRepository>();
builder.Services.AddScoped<ISourcingRepository, SourcingRepository>();
builder.Services.AddScoped<IWhatsAppInboundRepository, WhatsAppInboundRepository>();
builder.Services.AddScoped<ISourcingLeadFitScoringAgent, SourcingLeadFitScoringAgent>();
builder.Services.AddScoped<ISourcingService, SourcingService>();
builder.Services.AddScoped<IMarketingMetaCampaignRepository, MarketingMetaCampaignRepository>();
builder.Services.AddScoped<IMarketingMetaInsightsSnapshotRepository, MarketingMetaInsightsSnapshotRepository>();
builder.Services.AddHttpClient("MetaGraph", client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient("AzureOpenAI", client =>
{
    var timeoutSeconds = builder.Configuration.GetValue<int?>("AzureOpenAI:ImageRequestTimeoutSeconds") ?? 300;
    if (timeoutSeconds < 30) timeoutSeconds = 30;
    if (timeoutSeconds > 600) timeoutSeconds = 600;
    client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
});
builder.Services.AddScoped<IMetaAdsService, MetaAdsService>();
builder.Services.AddHttpClient(CalendlyService.HttpClientName, client =>
{
    client.BaseAddress = new Uri("https://api.calendly.com/");
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddScoped<ICalendlyService, CalendlyService>();

// Add HttpClient for NexaClient with named client
builder.Services.AddHttpClient("Nexa", client =>
{
    var baseUrl = builder.Configuration["Nexa:BaseUrl"] ?? "http://localhost:5278/";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(
        builder.Configuration.GetValue<int?>("Nexa:RequestTimeoutSeconds") ?? 15);
});

// Documents function upload — no BaseAddress (full URL + x-functions-key avoids query-string loss)
builder.Services.AddHttpClient("Documents", client =>
{
    client.Timeout = TimeSpan.FromSeconds(120);
});

builder.Services.AddHttpClient("Twilio", client =>
{
    client.Timeout = TimeSpan.FromSeconds(120);
});

// DocumentService (download-url / analysis / etc)
builder.Services.AddHttpClient("DocumentService", client =>
{
    var baseUrl = builder.Configuration["DocumentService:BaseUrl"];
    if (!string.IsNullOrWhiteSpace(baseUrl))
        client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(120);
});

builder.Services.AddScoped<INexaClient, NexaClient>();
builder.Services.AddHttpClient<IEmailService, EmailService>();
builder.Services.AddHttpClient<INexaMessengerWhatsAppClient, NexaMessengerWhatsAppClient>();
builder.Services.AddHttpClient<INexaMessengerWhatsAppRoutesClient, NexaMessengerWhatsAppRoutesClient>();
builder.Services.AddScoped<IWhatsAppMessengerRouteSyncService, WhatsAppMessengerRouteSyncService>();

// Add auth services
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();
builder.Services.AddSingleton<INexaTokenStore, NexaTokenStore>();
builder.Services.AddSingleton<IAuthLinkTokenStore, AuthLinkTokenStore>();

builder.Services.AddScoped<SqlWorkflowDefinitionRepository>();
builder.Services.AddScoped<IWorkflowDefinitionRepository>(sp =>
    sp.GetRequiredService<SqlWorkflowDefinitionRepository>());
builder.Services.AddScoped<SqlWorkflowExecutionRepository>();
builder.Services.AddScoped<IWorkflowExecutionRepository>(sp =>
    sp.GetRequiredService<SqlWorkflowExecutionRepository>());
builder.Services.AddScoped<SqlWorkflowStepExecutionRepository>();
builder.Services.AddScoped<IWorkflowStepExecutionRepository>(sp =>
    sp.GetRequiredService<SqlWorkflowStepExecutionRepository>());
builder.Services.AddScoped<SqlWorkflowHistoryRepository>();
builder.Services.AddScoped<IWorkflowHistoryRepository>(sp =>
    sp.GetRequiredService<SqlWorkflowHistoryRepository>());
builder.Services.AddScoped<SqlWorkflowEventReceiptRepository>();
builder.Services.AddScoped<IWorkflowEventReceiptRepository>(sp =>
    sp.GetRequiredService<SqlWorkflowEventReceiptRepository>());
builder.Services.AddScoped<SqlWorkflowUnitOfWork>();
builder.Services.AddScoped<IWorkflowUnitOfWork>(sp =>
    sp.GetRequiredService<SqlWorkflowUnitOfWork>());
builder.Services.AddScoped<IWorkflowSqlSession>(sp =>
    sp.GetRequiredService<SqlWorkflowUnitOfWork>());
builder.Services.AddScoped<INexaDocumentsClient, NexaDocumentsClient>();
builder.Services.AddScoped<WorkflowProviderEmail, WorkflowEmailService>();
builder.Services.AddScoped<WorkflowProviderDocument, WorkflowDocumentService>();
builder.Services.AddScoped<WorkflowProviderSignature, WorkflowSignatureService>();
builder.Services.AddScoped<WorkflowProviderCalendar, WorkflowScheduleMeetingService>();
builder.Services.AddScoped<IWhatsAppMessagingService, WhatsAppMessagingService>();
builder.Services.AddScoped<WorkflowProviderWhatsApp, WorkflowWhatsAppService>();
builder.Services.AddScoped<WorkflowProviderCall, WorkflowCallService>();
builder.Services.AddScoped<WorkflowAIService>();
builder.Services.AddScoped<WorkflowProviderAI>(sp => sp.GetRequiredService<WorkflowAIService>());
builder.Services.AddScoped<IWorkflowExecutionRetryService, WorkflowExecutionRetryService>();
builder.Services.AddScoped<IWorkflowTriggerDefinitionLookup>(sp =>
    sp.GetRequiredService<SqlWorkflowDefinitionRepository>());
builder.Services.AddScoped<IWorkflowTriggerService, WorkflowTriggerService>();
builder.Services.AddScoped<IWorkflowDueExecutionLookup>(sp =>
    sp.GetRequiredService<SqlWorkflowExecutionRepository>());
builder.Services.AddScoped<WorkflowDelayResumeService>();
if (backgroundWorkersEnabled) builder.Services.AddHostedService<WorkflowDelayResumeHostedService>();
builder.Services.AddScoped<IInterviewSessionRepository, SqlInterviewSessionRepository>();
builder.Services.AddScoped<IConversationInterviewService, ConversationInterviewService>();
builder.Services.AddScoped<IWorkflowInboundResumeService, WorkflowInboundResumeService>();
builder.Services.AddNexaWorkflowAutomation(options =>
{
    options.RegisterCoreActivities = false;
    options.MissingVariableBehavior = MissingVariableBehavior.Throw;
});
builder.Services.AddNextHireWorkflowActivities();

// CORS: en Development acepta cualquier puerto en loopback (Vite puede usar 5174, [::1], etc.).
var corsOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "http://localhost:5173",
    "https://localhost:5173",
    "http://127.0.0.1:5173",
    "https://127.0.0.1:5173",
    "http://[::1]:5173",
    "https://[::1]:5173",
};
var configuredFront = builder.Configuration["Frontend:BaseUrl"]?.Trim().TrimEnd('/');
if (!string.IsNullOrEmpty(configuredFront))
    corsOrigins.Add(configuredFront);
foreach (var o in builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? Array.Empty<string>())
{
    var t = o.Trim().TrimEnd('/');
    if (!string.IsNullOrEmpty(t))
        corsOrigins.Add(t);
}

static bool IsLocalDevFrontendOrigin(string origin)
{
    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        return false;

    if (uri.Scheme is not "http" and not "https")
        return false;

    if (uri.Host is "localhost" or "127.0.0.1" or "[::1]" or "0.0.0.0")
        return true;

    if (uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        return true;

    // Vite --host / pruebas desde el móvil en la misma red
    if (System.Net.IPAddress.TryParse(uri.Host, out var ip))
    {
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] == 10)
                return true;
            if (bytes[0] == 192 && bytes[1] == 168)
                return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                return true;
        }
    }

    return false;
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        if (builder.Environment.IsDevelopment())
        {
            // Dev: accept any browser origin (Vite ports, 127.0.0.1, LAN IP, etc.)
            policy.SetIsOriginAllowed(_ => true)
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials()
                  .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        }
        else
        {
            policy.WithOrigins(corsOrigins.ToArray())
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials();
        }
    });
});

// Public registration: limit scripted sign-ups per client address (same policy as LeadSphere). Trials stay protected by Nexa (verified e-mail, one per identity).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(nexthire_api.Controllers.PublicRegistrationRateLimit.PolicyName, http =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = builder.Configuration.GetValue("RateLimits:PublicRegistration:PerHour", 20),
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0,
            }));
});

var app = builder.Build();

// Configure the HTTP request pipeline.
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "NextHire API v1");
    c.RoutePrefix = "swagger";
    c.DisplayRequestDuration();
    c.EnableDeepLinking();
    c.EnableFilter();
    c.EnableValidator();
    c.DocExpansion(Swashbuckle.AspNetCore.SwaggerUI.DocExpansion.List);
    c.DefaultModelsExpandDepth(-1);
});

app.UseRouting();
app.UseCors("AllowFrontend");
app.UseRateLimiter();
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

if (app.Environment.IsDevelopment())
{
    app.Use(async (context, next) =>
    {
        var origin = context.Request.Headers.Origin.ToString();
        await next();
        if (!string.IsNullOrEmpty(origin)
            && !context.Response.Headers.ContainsKey("Access-Control-Allow-Origin"))
        {
            await ApplyCorsPolicyAsync(context, "AllowFrontend");
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogWarning(
                "CORS headers were missing; applied fallback. Origin={Origin} {Method} {Path} Status={Status}",
                origin,
                context.Request.Method,
                context.Request.Path,
                context.Response.StatusCode);
        }
    });
}

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<SalesAccessMiddleware>();
app.MapControllers();

// Onboarding and offboarding tables reference the employee tables, so their schema steps wait for the employees step
// (offboarding has no dependency on the onboarding tables, so the two run in parallel).
var coreHrEmployeesSchema = EnsureCoreHrEmployeesSchemaAsync(app.Services);

await Task.WhenAll(
    EnsureMarketingMetaCampaignsSchemaAsync(app.Services),
    EnsureMarketingMetaInsightsSnapshotsSchemaAsync(app.Services),
    EnsureSourcingCampaignsSchemaAsync(app.Services),
    EnsureSourcingSourceTypesAsync(app.Services),
    EnsureWhatsAppTenantMappingsAsync(app.Services),
    EnsureNhUsersSchemaAsync(app.Services),
    EnsureNexaUserTokensSchemaAsync(app.Services),
    EnsureCandidateTagsSchemaAsync(app.Services),
    EnsureAiAgentsSchemaAsync(app.Services),
    EnsureListIndexesAsync(app.Services),
    EnsureWorkflowAutomationSchemaAsync(app.Services),
    EnsureBillingMeteringSchemaAsync(app.Services),
    EnsureTrialRequestsSchemaAsync(app.Services),
    coreHrEmployeesSchema,
    EnsureCoreHrOnboardingSchemaAsync(app.Services, coreHrEmployeesSchema),
    EnsureCoreHrOffboardingSchemaAsync(app.Services, coreHrEmployeesSchema),
    EnsureCoreHrDocumentsHubSchemaAsync(app.Services, coreHrEmployeesSchema),
    EnsureCoreHrOrganizationSchemaAsync(app.Services, coreHrEmployeesSchema),
    EnsureCoreHrReportsSchemaAsync(app.Services, coreHrEmployeesSchema));

app.Lifetime.ApplicationStarted.Register(() =>
{
    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    var urls = app.Urls.Count > 0 ? string.Join(", ", app.Urls) : "(default)";
    logger.LogInformation(
        "API ready at {Urls}. CORS={CorsMode}",
        urls,
        app.Environment.IsDevelopment()
            ? "Development (any origin)"
            : "Production (Cors:Origins + Frontend:BaseUrl only)");
});

app.Run();

static async Task ApplyCorsPolicyAsync(HttpContext context, string policyName)
{
    var corsService = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Cors.Infrastructure.ICorsService>();
    var policyProvider = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider>();
    var policy = await policyProvider.GetPolicyAsync(context, policyName);
    if (policy is null)
        return;

    var result = corsService.EvaluatePolicy(context, policy);
    corsService.ApplyResult(result, context.Response);
}

static async Task EnsureTrialRequestsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try { await scope.ServiceProvider.GetRequiredService<nexthire_api.Billing.ITrialStarter>().EnsureSchemaAsync(); }
    catch (Exception ex) { logger.LogError(ex, "Failed to ensure nh_trial_requests schema (free trials cannot be requested)."); }
}

static async Task EnsureBillingMeteringSchemaAsync(IServiceProvider services)
{
    var logger = services.GetRequiredService<ILogger<Program>>();
    try
    {
        await services.GetRequiredService<IMeteringStore>().EnsureSchemaAsync();
        logger.LogInformation("nh_billing_usage table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure nh_billing_usage schema (metering records cannot be stored).");
    }
}

static async Task EnsureWhatsAppTenantMappingsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IWhatsAppInboundRepository>();
    var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureTenantMappingsSchemaAsync();
        await repo.EnsureConversationReadSchemaAsync();
        await repo.EnsureMessageDeliverySchemaAsync();
        await repo.SyncTenantMappingsFromConfigAsync(configuration);
        logger.LogInformation("whatsapp_tenant_mappings table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure whatsapp_tenant_mappings schema.");
    }
}

static async Task EnsureSourcingCampaignsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<ISourcingRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureCampaignsSchemaAsync();
        logger.LogInformation("sourcing_campaigns table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure sourcing_campaigns schema.");
    }
}

static async Task EnsureSourcingSourceTypesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<ISourcingRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureDefaultSourceTypesAsync();
        logger.LogInformation("sourcing_source_types defaults are ready (public_apply, whatsapp, meta_ads).");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to seed sourcing_source_types defaults.");
    }
}

static async Task EnsureNexaUserTokensSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<INexaTokenRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("nexa_user_tokens table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure nexa_user_tokens schema. Org invites may fail after API restart.");
    }
}

static async Task EnsureListIndexesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IApplicationsRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureListIndexesAsync();
        logger.LogInformation("List query indexes are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure list query indexes.");
    }
}

static async Task EnsureCandidateTagsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<ICandidateRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureTagsSchemaAsync();
        await repo.EnsureNotesSchemaAsync();
        logger.LogInformation("candidate_tags schema is ready.");
        logger.LogInformation("candidate_notes schema is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure candidate_tags schema.");
    }
}

static async Task EnsureAiAgentsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IOrgAgentRepository>();
    var chat = scope.ServiceProvider.GetRequiredService<IAgentChatRepository>();
    var usage = scope.ServiceProvider.GetRequiredService<ITokenUsageRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        await chat.EnsureSchemaAsync();
        await usage.EnsureSchemaAsync();
        logger.LogInformation("NextHire AI agent tables are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure NextHire AI agent schema.");
    }
}

static async Task EnsureNhUsersSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("nh_users schema is ready (nexa_user_id nullable for pending invites).");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure nh_users schema. Org user invites may fail.");
    }
}

static async Task EnsureMarketingMetaCampaignsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IMarketingMetaCampaignRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("marketing_meta_campaigns table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(
            ex,
            "Failed to ensure marketing_meta_campaigns schema. Meta campaign creates may fail to persist locally.");
    }
}

static async Task EnsureMarketingMetaInsightsSnapshotsSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var repo = scope.ServiceProvider.GetRequiredService<IMarketingMetaInsightsSnapshotRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("marketing_meta_insights_snapshots table is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure marketing_meta_insights_snapshots schema.");
    }
}

static async Task EnsureWorkflowAutomationSchemaAsync(IServiceProvider services)
{
    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<SqlWorkflowDefinitionRepository>();
    var interviews = scope.ServiceProvider.GetRequiredService<IInterviewSessionRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        await interviews.EnsureSchemaAsync();
        logger.LogInformation("NextHire workflow automation tables are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure workflow automation schema.");
    }
}

static async Task EnsureCoreHrEmployeesSchemaAsync(IServiceProvider services)
{
    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IEmployeeRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR employee tables are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR employees schema.");
    }
}

static async Task EnsureCoreHrDocumentsHubSchemaAsync(IServiceProvider services, Task employeesSchemaReady)
{
    await employeesSchemaReady;

    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IHrDocumentRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR documents hub schema is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR documents hub schema.");
    }
}

static async Task EnsureCoreHrOrganizationSchemaAsync(IServiceProvider services, Task employeesSchemaReady)
{
    await employeesSchemaReady;

    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IOrganizationRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR organization schema is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR organization schema.");
    }
}

static async Task EnsureCoreHrReportsSchemaAsync(IServiceProvider services, Task employeesSchemaReady)
{
    await employeesSchemaReady;

    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IHrReportsRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR reports schema is ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR reports schema.");
    }
}

static async Task EnsureCoreHrOnboardingSchemaAsync(IServiceProvider services, Task employeesSchemaReady)
{
    await employeesSchemaReady;

    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IOnboardingRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR onboarding tables are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR onboarding schema.");
    }
}

static async Task EnsureCoreHrOffboardingSchemaAsync(IServiceProvider services, Task employeesSchemaReady)
{
    await employeesSchemaReady;

    await using var scope = services.CreateAsyncScope();
    var repo = scope.ServiceProvider.GetRequiredService<IOffboardingRepository>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        await repo.EnsureSchemaAsync();
        logger.LogInformation("NextHire Core HR offboarding tables are ready.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to ensure Core HR offboarding schema.");
    }
}
