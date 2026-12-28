using Fire3D.Application.Administration;
using Fire3D.Application.Email;
using Fire3D.Infrastructure.Administration;
using Fire3D.Infrastructure.Email;
using Fire3D.Infrastructure.Authentication;
using Fire3D.Application.Authentication.Avatar;
using Amazon.Runtime;

namespace Fire3D.API.Extensions;

public static class ApplicationExtensions
{
    private static bool PayosHttps(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.Scheme=="https" && !uri.IsLoopback && string.IsNullOrEmpty(uri.UserInfo);
    public static IServiceCollection AddApplication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(configuration);
        services.AddScoped<Fire3D.Application.Billing.IBillingService,Fire3D.Infrastructure.Billing.BillingService>();
        Fire3D.API.Authorization.LearnerContinuationAuthentication.AddLearnerContinuation(services,configuration);
        services.AddScoped<Fire3D.Application.Learning.ILearnerSessions,Fire3D.Infrastructure.Learning.LearnerSessions>();
        services.AddHostedService<Fire3D.Infrastructure.Workers.StaleLearnerSessionWorker>();
        services.AddScoped<Fire3D.Application.Learning.IBuildingQrCodes,Fire3D.Infrastructure.Learning.BuildingQrCodes>();
        services.AddScoped<Fire3D.Application.Administration.IPlatformServiceAdmin,Fire3D.Infrastructure.Administration.PlatformServiceAdmin>();
        services.AddScoped<Fire3D.Application.Content.IContentGates,Fire3D.Infrastructure.Content.ContentGates>();
        services.AddScoped<Fire3D.Application.Content.ILearnMediaStore,Fire3D.Infrastructure.Content.LearnMediaStore>();
        services.AddScoped<Fire3D.Application.Content.ILearnMediaService,Fire3D.Application.Content.LearnMediaService>();
        services.AddScoped<Fire3D.Application.Ai.IKnowledgeSourceFileStore,Fire3D.Infrastructure.Ai.KnowledgeSourceFileStore>();
        services.AddScoped<Fire3D.Application.Ai.IKnowledgeSourceFileService,Fire3D.Application.Ai.KnowledgeSourceFileService>();
        services.AddScoped<Fire3D.Application.Buildings.IBuildingPlanDocumentStore,Fire3D.Infrastructure.Buildings.BuildingPlanDocumentStore>();
        services.AddScoped<Fire3D.Application.Buildings.IBuildingPlanDocuments,Fire3D.Application.Buildings.BuildingPlanDocumentService>();
        services.AddOptions<Fire3D.Application.Content.PlatformCacheOptions>().Bind(configuration.GetSection(Fire3D.Application.Content.PlatformCacheOptions.Section))
            .Validate(o => o.PollSeconds is >= 1 and <= 300 && o.MaxEventsPerRun is >= 1 and <= 1000, "PlatformCache PollSeconds must be 1-300 and MaxEventsPerRun 1-1000.").ValidateOnStart();
        services.AddSingleton<Fire3D.Application.Content.IPlatformCacheVersions,Fire3D.Infrastructure.Content.RedisPlatformCacheVersions>();
        services.AddHostedService<Fire3D.Infrastructure.Content.PlatformCacheInvalidationWorker>();
        // No ValidateOnStart (#176): invalid AI settings once took the whole API down. They now leave AI off (Configured=false),
        // the worker logs the problem and /health/ready lists it (OrganizationAiConfigurationCheck). A value of the wrong type
        // (TimeoutSeconds=abc) would throw on every read, so the binder failure is kept as Unreadable instead.
        services.AddOptions<Fire3D.Application.Ai.OrganizationAiOptions>().Configure(options =>
        {
            try { configuration.GetSection(Fire3D.Application.Ai.OrganizationAiOptions.Section).Bind(options); }
            catch (InvalidOperationException) { options.MarkUnreadable(); }
        });
        services.AddScoped<Fire3D.Application.Ai.IOrganizationAiGates,Fire3D.Infrastructure.Ai.OrganizationAiGates>();
        services.AddScoped<Fire3D.Application.Ai.IAiProviderClient,Fire3D.Infrastructure.Ai.FastApiAiClient>();
        // No HttpClient timeout (default 100 s): every caller cancels on its own wait (adapter calls via TimeoutFor, the /ready probe
        // after 5 s, source warming after TimeoutSeconds). Otherwise a scenario draft allowed 150 s would still be cut at 100 s (#204).
        services.AddHttpClient(Fire3D.Infrastructure.Ai.FastApiAiClient.ClientName, client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        services.AddSingleton<Fire3D.Application.Ai.IAiProviderProbe,Fire3D.Infrastructure.Ai.FastApiProviderProbe>();
        services.AddScoped<Fire3D.Application.Ai.IKnowledgeSourceVerifier,Fire3D.Infrastructure.Ai.KnowledgeSourceVerifier>();
        services.AddHttpClient(Fire3D.Infrastructure.Ai.KnowledgeSourceVerifier.ClientName).ConfigurePrimaryHttpMessageHandler(Fire3D.Infrastructure.Ai.KnowledgeSourceVerifier.CreateHandler);
        services.AddSingleton<Fire3D.Infrastructure.Ai.OrganizationAiWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Fire3D.Infrastructure.Ai.OrganizationAiWorker>());
        services.AddSingleton<Fire3D.Infrastructure.Ai.AiSourceIndex>();
        services.AddSingleton<Fire3D.Application.Ai.IAiSourceIndex>(sp => sp.GetRequiredService<Fire3D.Infrastructure.Ai.AiSourceIndex>());
        services.AddSingleton<Fire3D.Application.Ai.IAiSourceWarmer, Fire3D.Infrastructure.Ai.FastApiSourceWarmer>();
        services.AddHostedService<Fire3D.Infrastructure.Ai.KnowledgeSourceWarmWorker>();
        services.AddExceptionHandler<BillingExceptionHandler>();
        services.AddOptions<Fire3D.Application.Billing.PayosOptions>()
            .Bind(configuration.GetSection(Fire3D.Application.Billing.PayosOptions.Section))
            .Validate(options => !(options.Enabled || options.WorkerEnabled) ||
                (!string.IsNullOrWhiteSpace(options.ClientId) && !string.IsNullOrWhiteSpace(options.ApiKey) && !string.IsNullOrWhiteSpace(options.ChecksumKey)), "PayOS requires ClientId, ApiKey and ChecksumKey when checkout or recovery is enabled.")
            .Validate(options => !options.Enabled || (PayosHttps(options.ReturnUrl) && PayosHttps(options.CancelUrl)), "PayOS ReturnUrl and CancelUrl must be absolute non-loopback HTTPS URLs.")
            .Validate(options => !(options.Enabled || options.WorkerEnabled) ||
                (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("PayosRequestExecutor")) && !string.IsNullOrWhiteSpace(configuration.GetConnectionString("PayosWebhookExecutor"))), "PayOS requires separate least-privilege request and webhook executor connections.")
            .Validate(options => options.PollSeconds is >= 5 and <= 300, "PayOS PollSeconds must be 5–300.")
            .ValidateOnStart();
        services.AddScoped<Fire3D.Application.Billing.IPayosProvider,Fire3D.Infrastructure.Billing.PayosSdkProvider>();
        services.AddHttpClient("fet3d-payos");
        services.AddScoped<Fire3D.Infrastructure.Billing.PayosExecutor>();
        services.AddScoped<Fire3D.Application.Billing.IPayosPayments,Fire3D.Infrastructure.Billing.PayosPayments>();
        services.AddHostedService<Fire3D.Infrastructure.Workers.PayosRecoveryWorker>();
        services.Configure<Fire3D.Infrastructure.Billing.BillingReminderOptions>(configuration.GetSection("BillingReminders"));
        services.AddScoped<Fire3D.Infrastructure.Billing.BillingReminders>();
        services.AddScoped<Fire3D.Application.Billing.IOrganizationNotifications,Fire3D.Infrastructure.Billing.OrganizationNotifications>();
        services.AddHostedService<Fire3D.Infrastructure.Billing.BillingReminderWorker>();
        services.AddScoped<IAdministrationStore, AdministrationStore>();
        services.AddScoped<Fire3D.Application.Reporting.IAuditQueries,Fire3D.Infrastructure.Reporting.AuditQueries>();
        services.AddScoped<Fire3D.Application.Reporting.IOperationsQueries,Fire3D.Infrastructure.Reporting.OperationsQueries>();
        services.AddOptions<Fire3D.Application.Reporting.LearnerAnalyticsOptions>().Bind(configuration.GetSection(Fire3D.Application.Reporting.LearnerAnalyticsOptions.Section))
            .Validate(o => o.ActiveSessionSeconds is >= 10 and <= 3600, "Analytics:ActiveSessionSeconds must be 10-3600.").ValidateOnStart();
        services.AddScoped<Fire3D.Application.Reporting.ILearnerAnalytics,Fire3D.Infrastructure.Reporting.LearnerAnalytics>();
        services.AddScoped<AvatarStore>();
        services.AddScoped<IAvatarStore>(provider => provider.GetRequiredService<AvatarStore>());
        services.AddScoped<IAvatarCleanupStore>(provider => provider.GetRequiredService<AvatarStore>());
        services.AddScoped<IAvatarService, AvatarService>();
        var awsOptions = configuration.GetAWSOptions();
        var accessKey = configuration["AWS:AccessKey"];
        var secretKey = configuration["AWS:SecretKey"];
        if (string.IsNullOrWhiteSpace(accessKey) != string.IsNullOrWhiteSpace(secretKey))
            throw new InvalidOperationException("AWS:AccessKey and AWS:SecretKey must be configured together.");
        if (!string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey))
            awsOptions.Credentials = new BasicAWSCredentials(accessKey, secretKey);
        services.AddDefaultAWSOptions(awsOptions); services.AddAWSService<Amazon.S3.IAmazonS3>(); services.AddScoped<Fire3D.Application.Storage.IStorageService, Fire3D.Infrastructure.Storage.S3StorageService>();
        services.AddScoped<Fire3D.Application.Ifc.IIfcReadStore, Fire3D.Infrastructure.Ifc.IfcReadStore>();
        services.AddScoped<Fire3D.Application.Ifc.IEditorPreviewStore, Fire3D.Infrastructure.Ifc.EditorPreviewStore>();
        services.AddScoped<Fire3D.Application.Ifc.IPreviewDownloadSigner, Fire3D.Infrastructure.Storage.S3PreviewDownloadSigner>();
        services.AddScoped<Fire3D.Application.Ifc.IAnnotationStore, Fire3D.Infrastructure.Ifc.AnnotationStore>();
        services.AddScoped<Fire3D.Application.Ifc.IEquipmentCandidates, Fire3D.Infrastructure.Ifc.EquipmentCandidates>();
        services.AddScoped<Fire3D.Application.Ifc.IPackageStorage, Fire3D.Infrastructure.Storage.S3PackageStorage>();
        services.AddScoped<Fire3D.Application.Ifc.IRuntimePackageFiles, Fire3D.Infrastructure.Ifc.RuntimePackageFilesStore>();
        services.AddOptions<Fire3D.Application.Ifc.RedisProcessingOptions>().Bind(configuration.GetSection("Redis"))
            .Validate(o => !o.Enabled || (!string.IsNullOrWhiteSpace(o.Host) && Uri.CheckHostName(o.Host) != UriHostNameType.Unknown && o.Port is >= 1 and <= 65535 && !string.IsNullOrWhiteSpace(o.Password)), "Enabled Redis requires Host, Port and Password.")
            .Validate<Microsoft.Extensions.Hosting.IHostEnvironment>((o, env) => !o.Enabled || o.Ssl || env.IsDevelopment(), "Redis requires TLS outside Development.")
            .Validate(o => o.PendingIdleSeconds is >= 60 and <= 3600 && o.RecoverySeconds is >= 5 and <= 300 && o.HandoffTimeoutSeconds is >= 60 and <= 3600 && o.RetentionDays is >= 1 and <= 90 && o.Group == "fet3d-processing-bridge-v1", "Redis processing recovery settings are invalid.")
            .ValidateOnStart();
        services.AddSingleton<Fire3D.Application.Ifc.IProcessingStream, Fire3D.Infrastructure.Ifc.RedisProcessingStream>();
        services.AddOptions<Fire3D.Application.Ifc.ProcessingWorkerOptions>().Bind(configuration.GetSection("ProcessingWorker"))
            .Validate(o => o.PollSeconds is >= 1 and <= 60, "ProcessingWorker PollSeconds must be 1-60.")
            .Validate(o => o.Transport is "Http" or "RedisStreams", "Use Http or RedisStreams processing transport.")
            .Validate(o => !o.ConsumerEnabled || o.Transport == "RedisStreams", "Processing consumer requires RedisStreams transport.")
            .Validate(o => !(o.Transport == "RedisStreams" && (o.DispatcherEnabled || o.ConsumerEnabled)) || configuration.GetValue<bool>("Redis:Enabled"), "RedisStreams transport requires Redis:Enabled=true.")
            .Validate(o => !(o.DispatcherEnabled && o.Transport == "RedisStreams") || !string.IsNullOrWhiteSpace(configuration.GetConnectionString("DispatcherExecutor")), "Redis publisher requires a restricted DispatcherExecutor connection.")
            .Validate(o => !(o.WorkerApiEnabled || o.ConsumerEnabled || o.DispatcherEnabled && o.Transport == "Http") || o.MachineKey.Length is >= 32 and <= 512, "Processing worker requires a separate machine key of 32-512 characters.")
            .Validate(o => !o.WorkerApiEnabled || (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("ProcessingExecutor")) && o.AllowedToolchains.Length > 0), "Worker API requires restricted ProcessingExecutor connection and an explicit toolchain allowlist.")
            .Validate(o => !(o.ConsumerEnabled || o.DispatcherEnabled && o.Transport == "Http") || (Uri.TryCreate(o.WorkerUrl,UriKind.Absolute,out var url) && url.Scheme=="https" && string.IsNullOrEmpty(url.UserInfo)), "HTTP delivery requires a configured HTTPS worker URL.")
            // BE#110: the Redis publisher does not skip package jobs, so pull is combined only with the HTTP dispatcher (or none).
            .Validate(o => o.IsValidPullMode(o.PackagePullEnabled), "Package pull requires the worker API and the Http transport.")
            .Validate(o => o.MaxConsecutiveLeaseExpirations > 0, "ProcessingWorker MaxConsecutiveLeaseExpirations must be positive.")
            .Validate(o => Fire3D.Application.Ifc.ProcessingWorkerOptions.IsValidLeaseSeconds(o.PackageLeaseSeconds), "ProcessingWorker PackageLeaseSeconds must be 60-900.")
            // Geometry pull: same rule; the Geometry worker on the VM leases Geometry jobs and the HTTP dispatcher skips them.
            .Validate(o => o.IsValidPullMode(o.GeometryPullEnabled), "Geometry pull requires the worker API and the Http transport.")
            .Validate(o => !o.GeometryMap2dEnabled || o.GeometryPullEnabled, "GeometryMap2dEnabled requires GeometryPullEnabled.")
            .Validate(o => Fire3D.Application.Ifc.ProcessingWorkerOptions.IsValidLeaseSeconds(o.GeometryLeaseSeconds), "ProcessingWorker GeometryLeaseSeconds must be 60-900.")
            .ValidateOnStart();
        services.AddAuthentication().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions,Fire3D.API.Authorization.ProcessingWorkerAuthentication>(Fire3D.API.Authorization.ProcessingWorkerAuthentication.SchemeName,_=>{});
        services.AddScoped<Fire3D.Infrastructure.Ifc.ProcessingRuntimeStore>();
        services.AddScoped<Fire3D.Application.Ifc.IRevisionProcessingStore>(p=>p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingRuntimeStore>());
        services.AddScoped<Fire3D.Application.Ifc.IProcessingWorkerGate>(p=>p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingRuntimeStore>());
        services.AddScoped<Fire3D.Application.Ifc.IProcessingDispatchGate>(p=>p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingRuntimeStore>());
        services.AddHttpClient("processing-worker").ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler { AllowAutoRedirect=false });
        services.AddHostedService<Fire3D.Infrastructure.Ifc.ProcessingDispatcher>();
        services.AddScoped<Fire3D.Infrastructure.Ifc.ProcessingStreamStore>();
        services.AddScoped<Fire3D.Application.Ifc.IProcessingStreamDispatchGate>(p => p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingStreamStore>());
        services.AddScoped<Fire3D.Application.Ifc.IProcessingStreamConsumerGate>(p => p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingStreamStore>());
        services.AddHostedService<Fire3D.Infrastructure.Ifc.RedisProcessingPublisher>();
        services.AddHostedService<Fire3D.Infrastructure.Ifc.RedisProcessingConsumer>();
        services.AddScoped<Fire3D.Application.Ifc.IProcessingStreamRecoveryGate>(p => p.GetRequiredService<Fire3D.Infrastructure.Ifc.ProcessingStreamStore>());
        services.AddHostedService<Fire3D.Infrastructure.Ifc.RedisProcessingRecovery>();
        services.AddScoped<Fire3D.Application.Ifc.IIfcWriteStore, Fire3D.Infrastructure.Ifc.IfcWriteStore>();
        services.AddOptions<Fire3D.Application.Ifc.IfcUploadOptions>().Bind(configuration.GetSection("IfcUpload"))
            .Validate(o => !o.Enabled || (o.MaxBytes is > 0 && o.CleanupEnabled), "IfcUpload requires explicit positive MaxBytes and CleanupEnabled=true when enabled.").ValidateOnStart();
        services.AddScoped<Fire3D.Application.Ifc.IIfcUploadStore, Fire3D.Infrastructure.Ifc.IfcUploadStore>();
        services.AddOptions<Fire3D.Application.Ifc.IfcProcessingOptions>().Bind(configuration.GetSection("IfcProcessing"))
            .Validate(o => Fire3D.Application.Ifc.IfcProcessingOptions.IsValidDailyLimit(o.DailyLimitPerOrganization), "IfcProcessing DailyLimitPerOrganization must be 1-100000.").ValidateOnStart();
        services.AddScoped<Fire3D.Application.Ifc.IIfcSourceInspector, Fire3D.Infrastructure.Storage.IfcSourceInspector>();
        services.AddScoped<Fire3D.Application.Ifc.IIfcUploadService, Fire3D.Application.Ifc.IfcUploadService>();
        services.AddHostedService<Fire3D.Infrastructure.Ifc.IfcUploadCleanupWorker>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioWriteStore, Fire3D.Infrastructure.Scenarios.ScenarioWriteStore>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioPackageBuildStore, Fire3D.Infrastructure.Scenarios.ScenarioWriteStore>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioReadinessStore, Fire3D.Infrastructure.Scenarios.ScenarioReadinessStore>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioReadStore, Fire3D.Infrastructure.Scenarios.ScenarioReadStore>();
        services.AddScoped<Fire3D.Application.Scenarios.Commands.RejectScenarioVersion.IScenarioReviewStore, Fire3D.Infrastructure.Scenarios.ScenarioReviewStore>();
        services.AddScoped<Fire3D.Application.Scenarios.Queries.GetRuntimeCatalog.IRuntimeCatalogReadStore, Fire3D.Infrastructure.Scenarios.RuntimeCatalogReadStore>();
        services.AddOptions<Fire3D.Application.Scenarios.PlaytestOptions>().Bind(configuration.GetSection("Playtest"))
            .Validate(o=>!o.Enabled || (System.Text.Encoding.UTF8.GetByteCount(o.SigningKey) is >=32 and <=512 && !string.IsNullOrWhiteSpace(o.Issuer) && o.Issuer.Length<=200 && !string.IsNullOrWhiteSpace(o.Audience) && o.Audience.Length<=200 && o.SigningKey!=configuration["Jwt:SigningKey"] && o.Audience!=configuration["Jwt:Audience"]),"Enabled Playtest requires a separate signing key of at least 32 bytes, issuer and audience.").ValidateOnStart();
        services.AddScoped<Fire3D.Application.Scenarios.IPlaytestLifecycle,Fire3D.Infrastructure.Scenarios.PlaytestLifecycle>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioFloorMapStore,Fire3D.Infrastructure.Scenarios.ScenarioFloorMapStore>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioFloorMap,Fire3D.Application.Scenarios.ScenarioFloorMapService>();
        services.AddOptions<Fire3D.Application.Releases.PublishingOptions>().Bind(configuration.GetSection("Publishing"));
        services.AddScoped<Fire3D.Application.Releases.IReleaseStore, Fire3D.Infrastructure.Releases.ReleaseWriteStore>();
        services.AddScoped<Fire3D.Application.Scenarios.IScenarioReviewQueries, Fire3D.Infrastructure.Scenarios.ScenarioReviewQueries>();
        services.AddScoped<Fire3D.Application.Expert.IExpertReviews, Fire3D.Infrastructure.Expert.ExpertReviews>();
        services.AddScoped<Fire3D.Application.FireSafety.IFireInfrastructureStore, Fire3D.Infrastructure.FireSafety.FireInfrastructureStore>();
        services.AddScoped<Fire3D.Application.FireSafety.IFireInfrastructureService, Fire3D.Application.FireSafety.FireInfrastructureService>();
        services.AddScoped<Fire3D.Application.FireSafety.IPlanDossierStore, Fire3D.Infrastructure.FireSafety.PlanDossierStore>();
        services.AddScoped<Fire3D.Application.FireSafety.IPlanDossierService, Fire3D.Application.FireSafety.PlanDossierService>();
        services.AddScoped<Fire3D.Application.Ifc.IIfcProcessingPolicies, Fire3D.Infrastructure.Ifc.IfcProcessingPolicies>();
        services.AddScoped<Fire3D.Application.Support.ISupportService,Fire3D.Infrastructure.Support.SupportService>();
        services.AddScoped<Fire3D.Application.Buildings.IBuildingAccessService,Fire3D.Infrastructure.Buildings.BuildingAccessService>();
        services.AddScoped<Fire3D.Application.Buildings.IBuildingReviewStore, Fire3D.Infrastructure.Buildings.BuildingReviewStore>();
        services.AddScoped<Fire3D.Application.Buildings.IBuildingStore, Fire3D.Infrastructure.Buildings.BuildingStore>();
        services.AddScoped<Fire3D.Application.Buildings.Queries.GetTrainings.ITrainingReadStore, Fire3D.Infrastructure.Buildings.TrainingReadStore>();
        services.AddMediatR(options =>
        {
            options.RegisterServicesFromAssembly(typeof(Fire3D.Application.Authentication.Commands.FirebaseLogin.ExchangeFirebaseTokenCommand).Assembly);
            var licenseKey = configuration["MediatR:LicenseKey"];
            if (!string.IsNullOrWhiteSpace(licenseKey)) options.LicenseKey = licenseKey;
        });

        // Email – Mailgun
        services.AddOptions<MailgunOptions>()
            .Bind(configuration.GetSection(MailgunOptions.SectionName))
            .Validate(o => o.IsValid(), "Mailgun: ApiKey, Domain và From là bắt buộc.")
            .ValidateOnStart();
        services.AddHttpClient<IEmailService, MailgunEmailService>();

        // FCM Notifications
        services.AddScoped<Fire3D.Application.Notifications.INotificationService, Fire3D.Infrastructure.Notifications.FcmNotificationService>();

        return services;
    }
}

