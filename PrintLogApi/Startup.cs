using System.IO.Compression;
using System.Reflection;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.JsonWebTokens;
using ModelContextProtocol.Authentication;
using PrintLogApi.Achievements;
using PrintLogApi.Achievements.Triggers;
using PrintLogApi.Authentication;
using PrintLogApi.Authentication.Devices;
using PrintLogApi.Authentication.Handlers;
using PrintLogApi.Authentication.Spoolman;
using PrintLogApi.Caching;
using PrintLogApi.Email;
using PrintLogApi.Extensions;
using PrintLogApi.Mcp;
using PrintLogApi.Middleware;
using PrintLogApi.Models.Smtp;
using PrintLogApi.Models.Stripe;
using PrintLogApi.OpenApi;
using PrintLogApi.PrinterCatalog;
using PrintLogApi.Serialization;
using PrintLogApi.Services;
using PrintLogApi.Services.Moonraker;
using PrintLogApi.Services.Push;
using PrintLogApi.Services.UserDeletion;
using PrintLogApi.SpoolTags;
using PrintLogApi.Telemetry;
using PrintLogApi.TestData;
using PrintLogApi.Users;
using PrintLogApi.Webhooks;
using PrintLogApi.YearRecaps;

namespace PrintLogApi;

public class Startup
{
    public Startup(IConfiguration configuration, IWebHostEnvironment env)
    {
        Configuration = configuration;
        Environment = env;
    }

    public IConfiguration Configuration { get; }
    public IWebHostEnvironment Environment { get; }

    // This method gets called by the runtime. Use this method to add services to the container.
    public void ConfigureServices(IServiceCollection services)
    {
        // A workspace the caller is not a member of is a 404, like a missing resource.
        services.AddControllers(options => options.Filters.Add<global::PrintLogApi.Workspaces.WorkspaceExceptionFilter>())
            .AddJsonOptions(options =>
            {
                // Insert, not assign: the chain already holds ASP.NET Core's
                // DefaultJsonTypeInfoResolver, and the source-generated context covers only the
                // hot response types (#67). Prepending keeps reflection as the fallback for
                // everything else. Assigning TypeInfoResolver here would drop that fallback and
                // break every endpoint whose payload is not listed in the context.
                options.JsonSerializerOptions.TypeInfoResolverChain.Insert(
                    0, PrintLogJsonSerializerContext.Default);
            });

        services.AddAutoMapper(cfg => cfg.AddMaps(typeof(Startup).Assembly));

        services.AddCors();

        // RFC 7807 bodies for responses that have none (#127). See ProblemDetailsStatusCodePages
        // for what this does and, as importantly, what it leaves alone.
        services.AddProblemDetails();

        ConfigureResponseCompression(services);

        services.AddHttpClient();

        ConfigureAuthentication(services);

        services.AddDbContext<PrintLogContext>((sp, opts) =>
        {
            opts.UseSqlServer(
                Configuration["ConnectionString:PrintLogDb"],
                sqlServerOptionsAction: sqlOptions =>
                {
                    sqlOptions.EnableRetryOnFailure(
                        maxRetryCount: 5,
                        maxRetryDelay: TimeSpan.FromSeconds(30),
                        errorNumbersToAdd: null);
                    sqlOptions.UseCompatibilityLevel(PrintLogContext.SqlServerCompatibilityLevel);
                });
            opts.AddAchievementInterceptors(sp);
        });

        services.AddPrintLogOpenApi(Configuration);

        services.Configure<PushOptions>(Configuration.GetSection(PushOptions.SectionName));
        services.Configure<UserOnboardingOptions>(Configuration.GetSection(UserOnboardingOptions.SectionName));

        var pushOptions = Configuration.GetSection(PushOptions.SectionName).Get<PushOptions>() ?? new PushOptions();
        var pushConfigured = false;

        if (pushOptions.Enabled && !pushOptions.HasValidOperationalValues())
        {
            // Degraded, never fatal — same contract as bad credentials below. Without this an
            // out-of-range timeout or TTL reports healthy at startup and then drops every push
            // at send time.
            Console.Error.WriteLine("Push options are out of range; push disabled.");
        }
        else if (pushOptions.Enabled && !string.IsNullOrWhiteSpace(pushOptions.ServiceAccountJson))
        {
            // Parse the credential HERE rather than lazily inside the client. Otherwise malformed
            // JSON deploys "healthy" and only surfaces as a swallowed exception on the first real
            // print failure — the worst possible time to discover it.
            try
            {
                GoogleCredential.FromJson(pushOptions.ServiceAccountJson);
                pushConfigured = true;
            }
            catch (Exception ex)
            {
                // Degraded, never fatal. See NoOpFcmClient.
                Console.Error.WriteLine($"Push credentials are invalid; push disabled. {ex.Message}");
            }
        }

        if (pushConfigured)
        {
            services.AddSingleton<IFcmClient, FirebaseFcmClient>();
        }
        else
        {
            services.AddSingleton<IFcmClient, NoOpFcmClient>();
        }

        ConfigureHealthChecks(services, pushConfigured);

        ConfigureCaching(services);

        services.AddSingleton<IAuthorizationHandler, HasScopeHandler>();
        services.AddTransient<IClaimsTransformation, ClaimsTransformer>();
        services.AddHttpContextAccessor();
        services.AddScoped<IPrincipal>(
            // IHttpContextAccessor is registered above, so the first dereference is safe.
            // HttpContext is not guaranteed: it would be null if IPrincipal were ever resolved
            // outside a request. Nothing resolves IPrincipal from DI today, so this factory
            // does not currently run at all. Both were already unguarded before nullable
            // analysis was enabled, so the null-forgive changes nothing.
            (sp) => sp.GetService<IHttpContextAccessor>()!.HttpContext!.User
        );
        services.AddTransient<IUserService, UserService>();
        services.AddTransient<IPrintService, PrintService>();
        services.AddScoped<Services.SlicerSettings.IPrintSlicerSettingsService, Services.SlicerSettings.PrintSlicerSettingsService>();
        services.AddTransient<IPrinterService, PrinterService>();
        services.AddTransient<IPrinterCategoryService, PrinterCategoryService>();
        services.AddTransient<ICommentService, CommentService>();
        services.AddScoped<SocialImageLookup>();
        services.AddScoped<SeoMetadataService>();
        services.AddScoped<IProcessedImageWriter, ProcessedImageWriter>();
        services.AddTransient<IFilamentService, FilamentService>();
        services.AddTransient<IMediaStorageQuotaService, MediaStorageQuotaService>();
        services.AddScoped<PrintLogApi.Services.PlanLimits.IPlanLimits, PrintLogApi.Services.PlanLimits.PlanLimits>();
        services.AddTransient<IFilamentImageService, FilamentImageService>();
        services.AddTransient<IPrinterImageService, PrinterImageService>();
        services.AddTransient<IUserApiKeyService, UserApiKeyService>();
        services.AddTransient<IUserDeletionService, UserDeletionService>();
        services.AddTransient<IAuth0Service, Auth0Service>();
        services.AddTransient<IPrinterMaintenanceService, PrinterMaintenanceService>();
        services.AddTransient<INotificationService, NotificationService>();
        services.AddTransient<IDeviceTokenService, DeviceTokenService>();
        // Paired devices and their scoped tokens (#148); the scheme and policy are in ConfigureAuthentication.
        services.AddTransient<Services.DeviceGrants.IDeviceGrantService, Services.DeviceGrants.DeviceGrantService>();
        services.AddScoped<Services.DeviceGrants.IDevicePairingNotifier, Services.DeviceGrants.DevicePairingNotifier>();
        services.AddTransient<IConnectionService, ConnectionService>();
        services.AddTransient<Services.Bridges.IBridgeService, Services.Bridges.BridgeService>();
        services.AddTransient<Services.Bridges.IBridgePrintGuard, Services.Bridges.BridgePrintGuard>();
        // The latest agent release a connection's check-in reports (printlog-bridge#39).
        // Singleton: it holds the versions read from GitHub.
        services.Configure<Services.AgentReleases.AgentReleaseOptions>(Configuration.GetSection(Services.AgentReleases.AgentReleaseOptions.SectionName));
        services.AddSingleton<Services.AgentReleases.IAgentReleaseCatalog, Services.AgentReleases.AgentReleaseCatalog>();
        services.AddHttpClient(Services.AgentReleases.AgentReleaseCatalog.HttpClientName, client =>
            {
                // GitHub refuses a request with no User-Agent.
                client.DefaultRequestHeaders.UserAgent.ParseAdd("3dprintlog-api");
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddTransient<IPrintEventService, PrintEventService>();
        services.AddTransient<IMoonrakerNotifierHandler, MoonrakerNotifierHandler>();
        services.AddTransient<IPrintFinishNotifier, PrintFinishNotifier>();
        services.AddTransient<IPrintStartNotifier, PrintStartNotifier>();
        services.AddTransient<IPushDispatchService, PushDispatchService>();
        services.AddTransient<ISubscriptionService, SubscriptionService>();
        services.AddTransient<IFileAttachmentService, FileAttachmentService>();
        services.AddTransient<IProjectService, ProjectService>();
        services.AddTransient<IFeedbackService, FeedbackService>();
        services.AddTransient<IMcpStatisticsService, McpStatisticsService>();
        services.Configure<Services.Spoolman.SpoolmanOptions>(Configuration.GetSection(Services.Spoolman.SpoolmanOptions.SectionName));
        services.AddTransient<Services.Spoolman.ISpoolmanConnectionService, Services.Spoolman.SpoolmanConnectionService>();
        // Singleton: it holds only HybridCache and CachedComputation, both singletons.
        services.AddSingleton<Services.Spoolman.ISpoolmanCredentialCache, Services.Spoolman.SpoolmanCredentialCache>();
        services.AddTransient<Services.Spoolman.ISpoolmanInventoryService, Services.Spoolman.SpoolmanInventoryService>();
        services.AddTransient<Services.Sync.ISyncSnapshotService, Services.Sync.SyncSnapshotService>();
        services.AddTransient<Services.Spoolman.ISpoolmanUsageRecorder, Services.Spoolman.SpoolmanUsageRecorder>();
        // Singleton: it is the registry of this process's open sockets (#178).
        services.AddSingleton<Services.Spoolman.SpoolmanSocketHost>();
        services.AddHostedService<Services.Spoolman.SpoolmanSocketSampler>();
        // The wall clock, as a dependency. Every analytics service reads "now" to close an
        // open-ended window (a filter with no ToDate means "up to now"), and a test that has
        // to construct its fixture relative to the real current date can only assert what is
        // true on most days — a streak that lapses at a month boundary, or a burn rate whose
        // trailing window straddles one, is not expressible at all. Singleton because
        // TimeProvider.System is stateless; the integration suite REPLACES this registration
        // with a SettableTimeProvider (see PinnedClockDataFactory) rather than adding a second
        // one, so this stays the single source of "now" for the whole app.
        services.AddSingleton(TimeProvider.System);
        services.AddAchievements();
        services.AddScoped<Services.Analytics.IAnalyticsService, Services.Analytics.AnalyticsService>();
        services.AddScoped<Services.Analytics.IActivityAnalyticsService, Services.Analytics.ActivityAnalyticsService>();
        services.AddScoped<Services.Analytics.IPrinterAnalyticsService, Services.Analytics.PrinterAnalyticsService>();
        services.AddScoped<Services.Analytics.IMaterialAnalyticsService, Services.Analytics.MaterialAnalyticsService>();
        services.AddScoped<Services.Analytics.ICostAnalyticsService, Services.Analytics.CostAnalyticsService>();
        services.AddScoped<Services.Analytics.IAccuracyAnalyticsService, Services.Analytics.AccuracyAnalyticsService>();

        services.AddSingleton<IBlobContainerProvisioner, BlobContainerProvisioner>();
        // Singleton is safe: the class holds no state.
        services.AddSingleton<IImageProcessingService, ImageProcessingService>();
        services.AddTransient<IBlobStorageService, AzureBlobStorageService>();

        services.AddSingleton<ICacheVersionService, CacheVersionService>();
        services.AddApplicationInsightsTelemetry();
        // The SDK stops adding its own correlation headers (Request-Context, and Request-Id where it
        // would) to outbound calls. Webhook receivers (#235) are third parties, and the SDK cannot
        // be told which hosts those are: their URLs are user data. This is process-wide, but narrow:
        // the runtime still adds traceparent to every other HttpClient's calls; only the webhook
        // client drops that too, through the no-output propagator on its handler
        // (WebhookHttpHandlerFactory). Dependency telemetry itself is unaffected.
        //
        // SQL command text is collected so a DTU spike can be traced to a statement, and then
        // cleared again by SqlCommandTextTelemetryProcessor on every call that was fast and
        // succeeded; see that type for the volume and privacy reasoning.
        services.ConfigureTelemetryModule<Microsoft.ApplicationInsights.DependencyCollector.DependencyTrackingTelemetryModule>(
            (module, _) =>
            {
                module.SetComponentCorrelationHttpHeaders = false;
                module.EnableSqlCommandTextInstrumentation = true;
            });
        // Who and how, on every item; then drop the rows that only ever say "still polling".
        // See each type's remarks for the numbers behind them.
        services.AddSingleton<ITelemetryInitializer, TelemetryEnrichmentInitializer>();
        services.AddSingleton<ITelemetryInitializer, EmailTokenRedactionInitializer>();
        services.AddSingleton<ITelemetryInitializer, ApiKeyRedactionInitializer>();
        services.AddSingleton<ITelemetryInitializer, TagUidRedactionInitializer>();
        services.AddSingleton<ITelemetryInitializer, WebhookTelemetryRedactionInitializer>();
        services.AddApplicationInsightsTelemetryProcessor<NoiseTelemetryProcessor>();
        services.AddApplicationInsightsTelemetryProcessor<SqlCommandTextTelemetryProcessor>();
        if (TelemetryEnvironment.IsDisabled(Environment, Configuration))
        {
            // Test runs, and then a developer machine, were reaching the production resource:
            // the per-environment appsettings set the key to "", which the SDK treats as unset,
            // so the base file's key won. Switching telemetry off here is deterministic whatever
            // the config layers say. Development opts back in with
            // ApplicationInsights:EnableInDevelopment; see TelemetryEnvironment.
            services.Configure<TelemetryConfiguration>(c => c.DisableTelemetry = true);
        }


        services.AddTransient<IEmailSender, SmtpEmailSender>();
        services.AddEmail(Configuration);
        services.AddSpoolTags(Configuration);
        services.AddPrinterCatalog(Configuration);
        services.AddYearRecaps(Configuration);
        services.AddOptions<Services.SlicerSettings.CuraSettingsRetentionOptions>()
            .Bind(Configuration.GetSection(Services.SlicerSettings.CuraSettingsRetentionOptions.SectionName));
        services.AddHostedService<Services.SlicerSettings.CuraSettingsRetentionJob>();
        // Fills in personal workspaces for what the previous app version wrote during a deploy.
        services.AddHostedService<global::PrintLogApi.Workspaces.WorkspaceCatchUpService>();
        services.AddScoped<global::PrintLogApi.Workspaces.IWorkspaceCallers, global::PrintLogApi.Workspaces.WorkspaceCallers>();
        services.AddScoped<global::PrintLogApi.Workspaces.IWorkspaceContext, global::PrintLogApi.Workspaces.WorkspaceContext>();
        services.AddSingleton<global::PrintLogApi.Workspaces.IWorkspaceAccess, global::PrintLogApi.Workspaces.WorkspaceAccess>();
        // Deletes accounts once their deactivation grace period is over. Replaced the Azure
        // Function that called the anonymous DELETE /api/Users/pending-deactivation.
        services.AddPendingUserDeletion(Configuration, Environment);
        services.AddWebhooks(Configuration, Environment);
        services.Configure<SmtpEmailSenderOptions>(options =>
        {
            options.Host = Configuration["ExternalProviders:Smtp:Host"];
            options.Port = int.Parse(Configuration["ExternalProviders:Smtp:Port"] ?? "587");
            options.Username = Configuration["ExternalProviders:Smtp:Username"];
            options.Password = Configuration["ExternalProviders:Smtp:Password"];
            options.SenderEmail = Configuration["ExternalProviders:Smtp:SenderEmail"];
            options.SenderName = Configuration["ExternalProviders:Smtp:SenderName"];
        });

        // Validated on start (AllowedReturnOrigins). A blank Stripe:WebhookSecret only turns the
        // webhook off (503), and is logged at Critical on startup in Production.
        services.AddStripeOptions(Configuration, Environment);
        Stripe.StripeConfiguration.ApiKey = Configuration["Stripe:SecretKey"];

        ConfigureMcpServer(services);

        // Per-user rate limiting for /mcp. The unit is HTTP requests (not tool calls); the
        // budget is partitioned by the authenticated internal user id.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out var retryAfter))
                {
                    // Rounded up, never down: Retry-After is whole seconds, and the connector
                    // token bucket refills at fractional intervals for most rates. Truncating
                    // sends a client that honours the header back before a token exists.
                    var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                    context.HttpContext.Response.Headers.RetryAfter =
                        seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                return System.Threading.Tasks.ValueTask.CompletedTask;
            };
            // Email endpoints (spec §6.8): a per-token budget, a webhook budget, and a ceiling
            // across all /api/email callers. All read Email:RateLimits; 0 disables, as in tests.
            options.AddPolicy<string, EmailRateLimiting.TokenPolicyImpl>(EmailRateLimiting.TokenPolicy);
            options.AddPolicy<string, EmailRateLimiting.EventsPolicyImpl>(EmailRateLimiting.EventsPolicy);
            // The global limiter runs in addition to each endpoint's own policy, so it also
            // carries the per-credential connector write budget (#151); see
            // ConnectorWriteRateLimiting for why it lives here rather than as a policy.
            options.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.CreateChained(
                EmailRateLimiting.CreateGlobalLimiter(Configuration),
                ConnectorWriteRateLimiting.CreateLimiter(Configuration));

            options.AddPolicy("mcp", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.User.GetUserId()?.ToString() ?? "anon",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Configuration.GetValue("Mcp:RateLimitPerMinute", 60),
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));

            // The anonymous docs endpoint has no user to partition on. Per socket peer, with the
            // same caveat as the anonymous "api" budget below: behind a front end that terminates
            // the connection, callers share one bucket, so the default stays generous.
            options.AddPolicy(Mcp.Docs.McpDocsEndpoint.RateLimitPolicy, httpContext =>
            {
                var limit = Configuration.GetValue("Mcp:DocsRateLimitPerMinute", 120);
                if (limit <= 0)
                {
                    return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("mcp-docs-unlimited");
                }

                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"mcp-docs:{ip}",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });

            // The anonymous printer catalog, like the docs endpoint above. The partition is the
            // socket peer (RemoteIpAddress), which is a client only when the host's forwarded
            // headers are on (ASPNETCORE_FORWARDEDHEADERS_ENABLED; check it is set on the App
            // Service); without them every request behind the front end shares one partition.
            options.AddPolicy(Controllers.PrinterModelsController.RateLimitPolicy, httpContext =>
            {
                var limit = httpContext.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<PrinterCatalogOptions>>().Value.RateLimitPerMinute;
                if (limit <= 0)
                {
                    return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("catalog-unlimited");
                }

                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"catalog:{ip}",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });

            // The Spoolman API (#177), partitioned by connection rather than by user, so a user's
            // own REST traffic cannot spend the budget their printers need, and one printer's
            // retry loop cannot starve another's. Generous: Moonraker reports usage every 5 s
            // and Mainsail polls /spool, both well inside it. 0 disables, as in tests.
            options.AddPolicy(Controllers.SpoolmanController.RateLimitPolicy, httpContext =>
            {
                var limit = Configuration.GetValue("Spoolman:RateLimitPerMinute", 600);
                var connection = httpContext.User.FindFirst(SpoolmanAuthentication.ConnectionIdClaim)?.Value;
                if (limit <= 0 || connection is null)
                {
                    return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("spoolman-unlimited");
                }

                return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"spoolman:{connection}",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });

            // Webhooks (#235): the test endpoint and the writes make the server resolve and call
            // hosts the caller chose, so each has a small per-user budget of its own. An endpoint
            // with one of these does not also get "api" (see the MapControllers convention).
            AddWebhookPolicy(options, Controllers.WebhooksController.TestRateLimitPolicy, "Webhooks:TestRateLimitPerMinute", 5);
            AddWebhookPolicy(options, Controllers.WebhooksController.WriteRateLimitPolicy, "Webhooks:WriteRateLimitPerMinute", 20);

            // Per-caller rate limiting for the REST controllers. Two separate budgets, because
            // the two populations behave nothing alike:
            //
            //  - Authenticated callers partition on the internal user id, which is exact. This
            //    is the budget that bounds a runaway slicer plugin or agent loop.
            //  - Anonymous callers partition on the remote IP. This bounds unauthenticated
            //    traffic to the public endpoints.
            //
            // Note what this policy does NOT cover: a request bearing an invalid API key never
            // reaches it. ApiKeyMiddleware short-circuits with a 401 and this middleware runs
            // later in the pipeline, so key guessing is throttled by that middleware's own
            // per-address failed-attempt guard (Api:InvalidApiKeyAttemptsPerMinute).
            //
            // Either budget is disabled by configuring it to 0 or less, which is how the
            // integration suite opts out (see appsettings.IntegrationTesting.json).
            options.AddPolicy("api", httpContext =>
            {
                var userId = httpContext.User.GetUserId();

                // Media endpoints get their own, much larger budget in their own partition.
                // A gallery page may hold up to 100 images, and on a cold cache the browser
                // requests all of them within a couple of seconds — so a handful of pages is
                // normal behaviour that would otherwise look exactly like a flood. Separate
                // partitions matter as much as the larger number: a burst of thumbnails must
                // not spend the budget the actual data calls on the same page need.
                var isMedia = httpContext.GetEndpoint()?.Metadata
                    .GetMetadata<MediaEndpointAttribute>() is not null;

                if (userId.HasValue)
                {
                    var authenticatedLimit = isMedia
                        ? Configuration.GetValue("Api:MediaRateLimitPerMinute", 1200)
                        : Configuration.GetValue("Api:RateLimitPerMinute", 300);

                    return authenticatedLimit <= 0
                        ? System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("api-user-unlimited")
                        : System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                            partitionKey: isMedia ? $"api-user-media:{userId.Value}" : $"api-user:{userId.Value}",
                            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                            {
                                PermitLimit = authenticatedLimit,
                                Window = TimeSpan.FromMinutes(1),
                                QueueLimit = 0,
                            });
                }

                var anonymousLimit = isMedia
                    ? Configuration.GetValue("Api:MediaRateLimitPerMinute", 1200)
                    : Configuration.GetValue("Api:AnonymousRateLimitPerMinute", 600);

                if (anonymousLimit <= 0)
                {
                    return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("api-anon-unlimited");
                }

                // NOTE: this is the socket peer, not necessarily the browser. Startup never calls
                // UseForwardedHeaders; only the host's ASPNETCORE_FORWARDEDHEADERS_ENABLED switch
                // makes RemoteIpAddress the client (as for the catalog policy above). Without it,
                // every anonymous caller behind the front end collapses into one shared bucket. The
                // default is set high enough that a shared bucket still clears normal public
                // traffic; tune Api:AnonymousRateLimitPerMinute (or set it to 0) rather than
                // trusting a client-supplied X-Forwarded-For, which a brute-forcer would rotate.
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: isMedia ? $"api-anon-media:{ip}" : $"api-anon:{ip}",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = anonymousLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });
        });
    }

    /// <summary>A fixed one-minute window per user; 0 or less disables it.</summary>
    private void AddWebhookPolicy(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions options, string policy, string setting, int defaultPerMinute)
    {
        options.AddPolicy(policy, httpContext =>
        {
            var limit = Configuration.GetValue(setting, defaultPerMinute);
            var userId = httpContext.User.GetUserId();
            if (limit <= 0 || userId is null)
            {
                return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter($"{policy}-unlimited");
            }

            return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"{policy}:{userId.Value}",
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                });
        });
    }

    /// <summary>See <see cref="ConfigureResponseCompression"/> for the measurements behind it.</summary>
    internal const int ZstandardQuality = 1;

    /// <summary>
    /// Zstandard-first response compression for the JSON the browser and mobile clients read.
    ///
    /// ENABLED OVER HTTPS, WHICH IS NOT THE FRAMEWORK DEFAULT. <c>EnableForHttps</c> defaults to
    /// false because compressing a TLS response leaks plaintext length, which is the lever BREACH
    /// pulls. That attack needs three things at once: a response body that mixes attacker-chosen
    /// input with a secret, an attacker able to make the victim's client issue that request
    /// repeatedly, and a way to observe the resulting sizes. The middle one does not hold here.
    /// This API is token-authenticated — a bearer token or an X-Api-Key header/query value — and
    /// nothing is attached to a cross-site request ambiently the way a cookie is, so an attacker
    /// cannot cause the victim's browser to issue an authenticated request at all. (The CORS
    /// policy is AllowAnyOrigin *without* AllowCredentials, which is the same statement from the
    /// other direction.) Leaving the default in place would mean shipping compression that never
    /// runs in production, since everything outside Development is behind UseHttpsRedirection.
    ///
    /// The body-shape check the issue asked for came back clean. The <c>searchText</c> family of
    /// query parameters is the obvious candidate for reflected input, but no summary response
    /// echoes it: <c>PagedList</c> carries only <c>Paging</c> and <c>Items</c>. The one endpoint
    /// that does return a secret alongside caller-supplied text is
    /// <c>POST /api/UserApiKeys</c> — <c>NewUserApiKeyDto</c> carries the generated key next to
    /// the caller's own Description — and it is safe for the reason above rather than by
    /// accident: only the key's owner can ever elicit that response. If cookie authentication is
    /// ever added, this decision has to be revisited before it ships, and that endpoint is where
    /// to start.
    ///
    /// COMPRESSION LEVELS ARE MEASURED, NOT GUESSED. On a 52 KB payload shaped like a print
    /// summary page (200 rows of repetitive JSON):
    ///
    ///     brotli Fastest        9.0% of raw     0.15 ms
    ///     brotli Optimal        9.0% of raw     0.42 ms
    ///     brotli SmallestSize   6.1% of raw    90.19 ms   (never use this)
    ///     gzip   Fastest       14.4% of raw     0.09 ms
    ///     gzip   Optimal        9.3% of raw     0.30 ms
    ///
    /// Brotli quality 1 (Fastest) already matches what gzip only reaches at Optimal, so paying
    /// for a higher brotli level buys nothing — and SmallestSize costs 600x the CPU for three
    /// percentage points, which on a request thread is a self-inflicted outage.
    ///
    /// Zstandard (.NET 11) was measured later, as bytes on the wire from the running API with
    /// unique titles and notes in every row. The table above compressed one buffer in one call;
    /// the serializer hands the middleware a response in many small writes, and brotli at
    /// quality 1 gets far less out of those on a large body:
    ///
    ///                          raw      zstd q1    brotli Fastest    gzip Fastest
    ///     one print           4,227      1,445             1,539           1,780
    ///     summary, 50 rows  148,334      6,158            48,158          12,437
    ///     summary, 250 rows 745,977     25,978           243,549          56,422
    ///
    /// Serving a cached 50-row summary also took about a quarter less CPU with zstd than with
    /// brotli. On single buffers, zstd quality 3 (the default) cost about a third more time than
    /// quality 1 and quality 5 about 4x, for sizes within 7% either way, so quality 1 is set
    /// explicitly.
    ///
    /// Every provider is therefore on its fast setting, including gzip, where the tempting choice is
    /// Optimal: it sends 35% fewer bytes for 0.2 ms more. That trade was taken and then
    /// reversed, because the two populations it applies to are not the same. Gzip is only
    /// reached by clients that do not offer brotli — a shrinking set of real users — but it is
    /// also whichever codec an attacker names in Accept-Encoding, and they will always name the
    /// expensive one. Paying 3x the CPU on a path selected mostly by adversaries is the wrong
    /// side of that trade, and gzip Fastest still removes ~86% of the bytes.
    ///
    /// That reasoning is bounded by response size. PagedRequest.PageSize is clamped to
    /// PagedRequest.MaxPageSize (250 rows, #314); before that it was an unconstrained int that
    /// flowed into Take(), so a caller could ask any of the paged endpoints for an arbitrarily
    /// large body. 250 rows can still be a large body, and an attacker still picks the codec, so
    /// it remains the reason not to spend extra CPU per byte here.
    ///
    /// Registration order decides between encodings a client offers at equal quality: Zstandard,
    /// then Brotli, then gzip. Clients that never ask for zstd are served as before.
    ///
    /// MIME types are the framework defaults (which already include application/json) plus
    /// application/problem+json, the content type of every validation and error response MVC
    /// produces. Note what is deliberately absent: text/event-stream. Compressing a streaming
    /// body buffers it, and /mcp negotiates that content type for its Streamable HTTP
    /// responses — adding it here would stall an agent's tool call until the response ended.
    /// </summary>
    private static void ConfigureResponseCompression(IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<ZstandardCompressionProvider>();
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/problem+json"]);
        });

        services.Configure<ZstandardCompressionProviderOptions>(o =>
            o.CompressionOptions = new ZstandardCompressionOptions { Quality = ZstandardQuality });
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
    }

    /// <summary>
    /// One memory cache, one budget, two APIs over it.
    ///
    /// <c>HybridCache</c> is the API for every compute-on-miss site, and the reason is stampede
    /// protection rather than tidiness: concurrent callers that miss on the same key await a
    /// single computation instead of each running the query. That matters most immediately
    /// after <see cref="ICacheVersionService"/> bumps a user's version, which invalidates all of
    /// their entries at exactly the moment their concurrency is highest.
    ///
    /// It does NOT stand up its own store. HybridCache resolves the <c>IMemoryCache</c>
    /// registered here for L1, so the ceiling below is the process-wide total and there is no
    /// second, untracked memory budget. No L2 is registered, deliberately — this is a
    /// single-instance app today, and adding a distributed store is a separate decision with its
    /// own consistency and latency arguments. The seam is now here if that changes.
    ///
    /// <c>IMemoryCache</c> stays injected at the sites that are not compute-on-miss: see
    /// <see cref="CacheVersionService"/> (the source of the version GUIDs, and synchronous),
    /// <c>ApiKeyMiddleware</c>'s failed-attempt counter and <c>UserApiKeyService</c>'s last-used
    /// throttle flag. Each is a counter or a flag whose value is the entry's existence, not the
    /// result of a computation worth sharing; routing them through GetOrCreateAsync would buy
    /// nothing and would change throttle semantics.
    ///
    /// On <see cref="CacheBudget.SizeLimitBytes"/> and why the unit changed, read
    /// <see cref="CacheBudget"/> — the limit is enforced in bytes because HybridCache charges
    /// serialized payload length and does not let you override it.
    ///
    /// <para>Expiration here is a memory bound, not a correctness mechanism: correctness comes
    /// from the version GUID in every key. Both windows are set because they answer different
    /// questions — <c>LocalCacheExpiration</c> caps how long L1 serves an entry, while
    /// <c>Expiration</c> is the overall lifetime a future L2 would also honour. Leaving the
    /// latter at its default while setting the former would put the two out of step the day an
    /// L2 is added.</para>
    /// </summary>
    private static void ConfigureCaching(IServiceCollection services)
    {
        services.AddMemoryCache(options =>
        {
            options.SizeLimit = CacheBudget.SizeLimitBytes;
            options.CompactionPercentage = 0.25; // Remove 25% of entries when limit reached
            options.ExpirationScanFrequency = TimeSpan.FromMinutes(2);
        });

        services.AddHybridCache(options =>
        {
            options.DefaultEntryOptions = new HybridCacheEntryOptions
            {
                Expiration = TimeSpan.FromMinutes(15),
                LocalCacheExpiration = TimeSpan.FromMinutes(15),
            };
        })
            // Binary, not JSON: as JSON the public print index would near the 1 MiB payload limit.
            .AddSerializer<Services.PublicPrints.PublicPrintIndex, Services.PublicPrints.PublicPrintIndexSerializer>();

        // Singleton: it holds only HybridCache and CachedComputation, both singletons.
        services.AddSingleton<Services.PublicPrints.PublicPrintIndexCache>();

        // Singleton: it holds only the scope factory, and the scopes it creates must be
        // independent of any request scope — which is the entire point. See CachedComputation.
        services.AddSingleton<CachedComputation>();
    }

    /// <summary>
    /// Two health checks with deliberately different jobs.
    ///
    /// "live" answers only "is this process serving requests", and is what Azure App Service
    /// is meant to poll. It must NOT touch the database: App Service pulls a failing instance
    /// from rotation and replaces it after a sustained failure, so a check that fails on a SQL
    /// blip would report every instance unhealthy at once and turn a recoverable database
    /// outage into a restart loop across the whole app.
    ///
    /// "ready" is the one that actually probes SQL Server — where knowing the database is
    /// unreachable is the entire point. Nothing polls it automatically today; it is for manual
    /// checks, and is the endpoint a post-deploy smoke test should call if one is ever added
    /// to the deploy workflow.
    /// </summary>
    private static void ConfigureHealthChecks(IServiceCollection services, bool pushConfigured)
    {
        services.AddHealthChecks()
            .AddCheck(LiveCheckName, () => HealthCheckResult.Healthy("Process is serving requests."), tags: [LiveTag])
            .AddDbContextCheck<PrintLogContext>(ReadyCheckName, tags: [ReadyTag])
            // Tagged "ready" deliberately: an untagged check appears on no endpoint at all, and a
            // deployment with bad Firebase credentials would look perfectly healthy while every
            // push is silently dropped.
            .AddCheck(PushCheckName, () => pushConfigured
                    ? HealthCheckResult.Healthy("Push notifications configured.")
                    : HealthCheckResult.Degraded("Push notifications are disabled or unconfigured."),
                tags: [ReadyTag]);
    }

    /// <summary>
    /// Writes the readiness report as JSON: overall status, the commit this build came from and
    /// one entry per check. The deploy workflow waits for its own commit here, because the old
    /// process keeps answering while the new one starts.
    ///
    /// Only the check name, status, and duration are emitted. A failing check's Exception and
    /// Description are deliberately left out — this endpoint is anonymous, and a SQL connection
    /// failure message carries the server name and often the credentials it tried.
    /// </summary>
    private static Task WriteHealthResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";

        var payload = new
        {
            status = report.Status.ToString(),
            commit = BuildCommit,
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                durationMs = entry.Value.Duration.TotalMilliseconds,
            }),
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }

    /// <summary>
    /// The git commit the SDK stamps into the informational version ("1.0.0+{commit}"), or null
    /// for a build made outside a git checkout, such as the Docker image's.
    /// </summary>
    private static readonly string? BuildCommit = typeof(Startup).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        .Split('+', 2).ElementAtOrDefault(1);

    private const string LiveTag = "live";
    private const string ReadyTag = "ready";
    private const string LiveCheckName = "self";
    private const string ReadyCheckName = "database";
    private const string PushCheckName = "push";

    private void ConfigureMcpServer(IServiceCollection services)
    {
        services.AddSingleton<Mcp.IMcpToolTelemetry, Mcp.McpToolTelemetry>();

        // The public docs (#129): fetched from the site's Markdown twins and served on /mcp and,
        // anonymously, on /mcp/docs. See McpDocsEndpoint for why that is a second endpoint.
        services.Configure<Mcp.Docs.DocsOptions>(Configuration.GetSection(Mcp.Docs.DocsOptions.SectionName));
        services.AddSingleton<Mcp.Docs.IDocsCatalog, Mcp.Docs.DocsCatalog>();
        services.AddHttpClient(Mcp.Docs.DocsCatalog.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Accept.ParseAdd("text/markdown");
                client.DefaultRequestHeaders.Accept.ParseAdd("text/plain;q=0.9");
            })
            // No redirects: the configured origin is the only host ever fetched, and a redirect
            // is the one way a response could move a request somewhere else.
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });

        services.AddMcpServer()
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
                options.ConfigureSessionOptions = Mcp.Docs.McpDocsEndpoint.ConfigureSessionOptions;
            })
            .AddAuthorizationFilters()
            .WithTools<Mcp.PrintLogReadTools>()
            .WithTools<Mcp.PrintLogWriteTools>()
            .WithTools<Mcp.Docs.PrintLogDocsTools>()
            // docs:// pages (#129) and the ui:// MCP Apps views (#130) share these handlers.
            // McpAppResources wraps the docs ones and keeps the views off /mcp/docs.
            .WithListResourcesHandler(Mcp.Apps.McpAppResources.ListResources)
            .WithListResourceTemplatesHandler(Mcp.Docs.McpDocsEndpoint.ListResourceTemplates)
            .WithReadResourceHandler(Mcp.Apps.McpAppResources.ReadResource)
            .WithRequestFilters(requestFilters =>
            {
                // Single choke point for tool errors AND telemetry: map our typed codes to safe
                // IsError results, replace any other exception with a generic detail-free message,
                // and record Mcp_ToolCalled with only non-sensitive fields.
                requestFilters.AddCallToolFilter(next => async (context, cancellationToken) =>
                {
                    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                    var toolName = context.Params?.Name ?? "unknown";
                    var telemetry = context.Services?.GetService<Mcp.IMcpToolTelemetry>();
                    var http = context.Services?.GetService<IHttpContextAccessor>();
                    var subjectHash = Mcp.McpUserContext.HashSubject(http?.HttpContext?.User);

                    void Record(string outcome) =>
                        telemetry?.ToolCalled(toolName, outcome, stopwatch.ElapsedMilliseconds, subjectHash);

                    try
                    {
                        var result = await next(context, cancellationToken);
                        Record(result.IsError == true ? "error" : "success");
                        return result;
                    }
                    catch (Mcp.McpToolException ex)
                    {
                        Record("error");
                        return new ModelContextProtocol.Protocol.CallToolResult
                        {
                            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = $"{ex.Code}: {ex.Message}" }],
                            IsError = true,
                        };
                    }
                    catch (System.OperationCanceledException)
                    {
                        throw;
                    }
                    catch (System.Exception ex) when (ex is System.ArgumentException or System.Text.Json.JsonException)
                    {
                        // Argument binding/shape failures from the MCP SDK (missing required
                        // parameter, wrong type, unknown property). Our own validation always
                        // throws McpToolException, so a raw ArgumentException/JsonException here
                        // describes the caller's payload, not an internal fault. Surface a fixed,
                        // detail-free hint so the caller corrects the call instead of retrying.
                        Record("error");
                        return new ModelContextProtocol.Protocol.CallToolResult
                        {
                            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = "invalid_arguments: One or more arguments were invalid — check the tool's parameter names and types." }],
                            IsError = true,
                        };
                    }
                    catch (System.Exception)
                    {
                        Record("error");
                        return new ModelContextProtocol.Protocol.CallToolResult
                        {
                            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = "An unexpected error occurred while processing the tool call." }],
                            IsError = true,
                        };
                    }
                });
            });
    }

    private void ConfigureAuthentication(IServiceCollection services)
    {
        var domain = $"https://{Configuration["Auth0:Domain"]}/";
        var bypassAuth = Environment.IsDevelopment() || Environment.IsEnvironment("E2ETesting");

        // The scheme an interactive user (browser or mobile app) authenticates with, as opposed
        // to the long-lived API keys ApiKeyMiddleware accepts. Normally the app's bearer scheme,
        // or the dev bypass handler when auth is bypassed.
        //
        // Overridable by configuration because the integration test host replaces authentication
        // wholesale with its own scheme; pinning "Bearer" there would 403 every authenticated
        // test. This is deployment configuration, never request input, and no deployed
        // environment sets it.
        var interactiveScheme = Configuration["Auth:InteractiveScheme"]
            ?? (bypassAuth ? "DevAuth" : JwtBearerDefaults.AuthenticationScheme);

        if (bypassAuth)
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "DevAuth";
                options.DefaultChallengeScheme = "DevAuth";
            })
            .AddScheme<AuthenticationSchemeOptions, DevAuthenticationHandler>("DevAuth", null);
        }
        else
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            // Default bearer scheme accepts ONLY the app API audience.
            .AddJwtBearer(jwtOptions =>
            {
                jwtOptions.Authority = domain;
                jwtOptions.Audience = Configuration["Auth0:ApiIdentifier"];
                // A device token (#148) is also sent as a bearer, and is DeviceTokenMiddleware's
                // to judge. Stepping aside keeps this scheme from logging a parse failure for
                // every bridge request; it would reject the value anyway.
                jwtOptions.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ctx =>
                    {
                        if (Authentication.Devices.DeviceTokenFormat.FromAuthorizationHeader(ctx.Request.Headers.Authorization.ToString()) is not null)
                        {
                            ctx.NoResult();
                        }

                        return Task.CompletedTask;
                    },
                };
            })
            // Isolated MCP bearer accepts ONLY the dedicated MCP audience. Never accept
            // MCP-audience tokens through the default scheme, nor app tokens through this one.
            .AddJwtBearer("McpBearer", jwtOptions =>
            {
                jwtOptions.Authority = domain;
                jwtOptions.Audience = Configuration["Auth0:McpIdentifier"];
            })
            // Policy scheme the McpAccess policy authenticates against. Challenges are routed
            // to the RFC 9728 metadata-advertising scheme so 401s reference protected-resource
            // metadata; forbids stay on McpBearer to emit a plain 403.
            .AddPolicyScheme("Mcp", null, options =>
            {
                options.ForwardAuthenticate = "McpBearer";
                options.ForwardChallenge = "McpChallenge";
                options.ForwardForbid = "McpBearer";
            })
            // RFC 9728 protected-resource metadata for the dedicated MCP resource.
            // null displayName is the supported "no display name" value; the SDK's parameter
            // is simply not annotated as nullable.
            .AddMcp("McpChallenge", null!, options =>
            {
                options.ResourceMetadata = new ProtectedResourceMetadata
                {
                    Resource = Configuration["Auth0:McpIdentifier"]!,
                    AuthorizationServers = { domain },
                    ScopesSupported = { "read:printdata", "write:printdata" },
                };
            });

            // Scope-based policy only applies outside Development (dev bypass token has no scopes)
            services.AddAuthorization(options =>
            {
                options.AddPolicy("read:messages", policy =>
                    policy.Requirements.Add(new HasScopeRequirement("read:messages", domain)));
            });
        }

        // Device pairing (#148): the DevicePairing scheme and policy, in every environment. Off
        // (fails closed) until the DevicePairing section names a client and an audience.
        services.AddDevicePairing(Configuration);

        // The Spoolman-compatible API's own credential (#176), in every environment: the dev
        // bypass does not reach /spoolman, because the policy below pins this scheme.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, Authentication.Spoolman.SpoolmanBasicAuthenticationHandler>(
                Authentication.Spoolman.SpoolmanAuthentication.Scheme, null);

        // These policies use custom requirements (not scope-based) and are needed in all environments
        services.AddAuthorization(options =>
        {
            // Every /spoolman endpoint. Pinning the scheme is what keeps JWTs, API keys and the
            // dev bypass out: authorization re-authenticates with SpoolmanBasic alone, so any
            // other identity arrives anonymous and is challenged with Spoolman's 401.
            options.AddPolicy(Authentication.Spoolman.SpoolmanAuthentication.Policy, policy =>
            {
                policy.AuthenticationSchemes.Add(Authentication.Spoolman.SpoolmanAuthentication.Scheme);
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(Authentication.Spoolman.SpoolmanAuthentication.ConnectionIdClaim);
            });

            // ApiKeyMiddleware authenticates any /api request bearing a valid X-Api-Key header or
            // api_key query parameter, in the "ApiUser" role. Those are long-lived credentials
            // living in printer config files; they must not be able to register or delete the
            // phones a user receives push notifications on.
            //
            // The scheme is pinned rather than only blacklisting the role, so a future
            // authentication scheme does not silently gain access. The role checks stay as
            // defence in depth; device tokens (#148) are refused the same way.
            options.AddPolicy("InteractiveUserOnly", policy =>
            {
                policy.AuthenticationSchemes.Add(interactiveScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx => !ctx.User.IsInRole("ApiUser")
                    && !ctx.User.IsInRole(Authentication.Devices.DeviceTokenMiddleware.Role));
            });

            options.AddPolicy("ViewPrint", policy =>
                policy.Requirements.Add(new PublicOrCreatorRequirement()));

            options.AddPolicy("ViewUserProfile", policy =>
                policy.Requirements.Add(new PublicOrUnlistedUserProfileRequirement()));

            // MCP endpoint baseline: the dedicated MCP bearer (or dev bypass), a mapped internal
            // user, AND at least one MCP data scope (read OR write). The specific read/write gate
            // is applied per tool class (McpRead / McpWrite), so a write-only agent still reaches
            // the endpoint but a completely unscoped token cannot even list tools.
            options.AddPolicy("Mcp", policy =>
            {
                policy.AuthenticationSchemes.Add(bypassAuth ? "DevAuth" : "Mcp");
                policy.Requirements.Add(new McpUserRequirement());
                policy.RequireAssertion(ctx =>
                {
                    if (bypassAuth)
                    {
                        return true; // dev bypass token carries no scopes
                    }

                    var scopes = (ctx.User.FindFirst("scope")?.Value ?? string.Empty).Split(' ');
                    return scopes.Contains("read:printdata") || scopes.Contains("write:printdata");
                });
            });

            // Read tools: baseline + the read:printdata scope.
            options.AddPolicy("McpRead", policy =>
            {
                policy.AuthenticationSchemes.Add(bypassAuth ? "DevAuth" : "Mcp");
                policy.Requirements.Add(new HasScopeRequirement("read:printdata", domain));
                policy.Requirements.Add(new McpUserRequirement());
            });

            // Write tools: baseline + the write:printdata scope. A write agent SHOULD also
            // request read:printdata to use the read tools, but is not required to for writes.
            options.AddPolicy("McpWrite", policy =>
            {
                policy.AuthenticationSchemes.Add(bypassAuth ? "DevAuth" : "Mcp");
                policy.Requirements.Add(new HasScopeRequirement("write:printdata", domain));
                policy.Requirements.Add(new McpUserRequirement());
            });
        });

        services.AddSingleton<IAuthorizationHandler, PrintViewStatusAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, UserProfileViewStatusAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, McpUserHandler>();
    }

    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env, PrintLogContext context)
    {
        // Build AutoMapper's configuration now, before the host serves a request. Its constructor
        // starts a background task (the license check) that logs, and that task inherits the
        // execution context of whoever builds it. Built lazily by the first request to resolve
        // IMapper, the task ran on another thread while that request was still in flight, and
        // Application Insights' telemetry initializers read the request's HttpContext through
        // IHttpContextAccessor from there. HttpContext is not thread-safe: the request thread
        // intermittently threw a NullReferenceException from HttpRequest.Query in ApiKeyMiddleware.
        // RequestExecutionContextLeakTests guards this.
        app.ApplicationServices.GetRequiredService<AutoMapper.IConfigurationProvider>();

        if (env.IsEnvironment("E2ETesting"))
        {
            context.Database.EnsureDeleted(); // Delete the test database
        }

        // Apply migrations for non-production environments (Production applies via pipeline)
        if (!env.IsEnvironment("IntegrationTesting") && !env.IsProduction())
        {
            context.Database.Migrate();
        }

        if (env.IsEnvironment("E2ETesting"))
        {
            E2EDataSeeder.Seed(context);
        }

        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
            app.UseHsts();
            app.UseHttpsRedirection();
        }

        // Inside the developer exception page so it sees an aborted request first and can
        // absorb it, and outside everything below so it covers any endpoint that awaits a
        // slow query — not just analytics, where the abort race was first noticed.
        app.UseClientAbortHandling();

        // Outside every middleware that writes a response body, which is the actual constraint:
        // this swaps IHttpResponseBodyFeature for a wrapper, so anything that has already
        // started writing would bypass it. That puts it above routing, endpoints and Swagger,
        // and below the HTTPS redirect (no point compressing a 307 with no body).
        //
        // It also sits inside UseClientAbortHandling so that anything thrown while finalizing
        // the compressed frame passes back through that handler. Do not read more into that
        // than it says. ResponseCompressionMiddleware calls FinishCompressionAsync inside its
        // try, NOT in a finally (verified against dotnet/aspnetcore release/10.0), so when a
        // downstream abort throws, finalization is skipped and compression adds no exception of
        // its own. The case this ordering covers is the narrower one where the handler ran to
        // completion but the socket is already gone. Even then the coverage is partial:
        // ClientAbortMiddleware matches only OperationCanceledException and
        // InvalidOperationException, so an IOException surfacing from a dead-socket write would
        // still escape. Widening that is a change to that middleware, not to this line.
        app.UseResponseCompression();

        app.UseCors(builder =>
        {
            builder.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Request-Context");
        });

        // Both wrap routing, authentication and ApiKeyMiddleware, because that is where the
        // body-less 404/405/401 responses come from (#127). Inside response compression, so the
        // problem bodies are compressed like any other JSON, and inside CORS, so they carry the
        // CORS headers a browser needs to read them. Neither touches /mcp.
        app.UseProblemDetailsStatusCodePages();
        app.UseRestResourceMetadataChallenge();
        // The same job for /spoolman, in Spoolman's {"message"} shape (#176).
        app.UseSpoolmanErrorBodies();

        // RFC 9728 metadata for the REST audience, which every REST 401 points at. Before
        // UseAuthentication, or the MCP SDK's handler answers this path with the MCP document;
        // see RestProtectedResource for that and for why REST needs a document of its own.
        app.UseRestProtectedResourceMetadata();

        // Spoolman's websockets (#178). Before routing and authentication, so the upgrade is
        // recognised when SpoolmanBasic authenticates the handshake. The server pings every 30 s
        // and drops a peer that has not answered within 60 s more, comfortably inside Azure App
        // Service's 230-second idle timeout and ahead of an older Moonraker that never pings.
        // Needs "Web sockets" switched on in App Service, General settings.
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            KeepAliveTimeout = TimeSpan.FromSeconds(60),
        });

        app.UseRouting();

        app.UseAuthentication();
        // Device tokens (#148) before API keys: it refuses a request carrying both, and on an
        // endpoint without [DeviceAccess] it answers 403 itself, so a device principal never
        // reaches authorization there.
        app.UseMiddleware<Authentication.Devices.DeviceTokenMiddleware>();
        app.UseApiKeyAuthentication();
        app.UseAuthorization();
        // After authorization so the /mcp partition key sees the authenticated MCP user and
        // unauthenticated requests are rejected (401/403) before consuming any budget.
        app.UseRateLimiter();
        // Map the Auth0 user id to the Upn, so we can add in our custom user ID as the NameIdentifier later.
        JsonWebTokenHandler.DefaultMapInboundClaims = true;
        JsonWebTokenHandler.DefaultInboundClaimTypeMap[JwtRegisteredClaimNames.Sub] = ClaimTypes.Upn;

        app.UsePrintLogOpenApi(Configuration);

        app.UseEndpoints(endpoints =>
        {
            // The "api" policy for every controller that does not name its own. A convention
            // runs after the controller's attributes, and the limiter reads the LAST
            // [EnableRateLimiting] it finds, so applying "api" unconditionally would silently
            // replace an endpoint's own policy (EmailController's per-token budget).
            endpoints.MapControllers().Add(endpoint =>
            {
                if (!endpoint.Metadata.OfType<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>().Any())
                {
                    endpoint.Metadata.Add(new Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute("api"));
                }
            });

            // Liveness: the path to configure under App Service > Monitoring > Health check.
            // Plain text, no dependencies — see ConfigureHealthChecks for why it stays shallow.
            endpoints.MapHealthChecks("/health", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains(LiveTag),
            }).AllowAnonymous();

            // Readiness: probes SQL Server and reports per-check detail. Used by people and by
            // the deploy workflow, not by the platform's own restart logic.
            endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains(ReadyTag),
                ResponseWriter = WriteHealthResponse,
            }).AllowAnonymous();

            // App Service's Always On pings "/" to keep the site warm; unmapped, that was ~300
            // 404s a day. Anonymous, outside OpenAPI, and on no rate-limit policy (the global
            // limiters only match /api/email and connector writes). NoiseTelemetryProcessor drops
            // its successful requests.
            endpoints.MapGet("/", () => Results.Ok()).AllowAnonymous().ExcludeFromDescription();

            // MCP endpoint (Streamable HTTP, stateless). The endpoint-level "Mcp" policy
            // enforces the dedicated MCP bearer + a mapped user before dispatch; the read/write
            // scope gate is applied per tool class (McpRead / McpWrite).
            endpoints.MapMcp("/mcp").RequireAuthorization("Mcp").RequireRateLimiting("mcp");

            // The public docs, anonymously (#129). Same server registration, narrowed to the docs
            // tools per request by McpDocsEndpoint.ConfigureSessionOptions; /mcp above is untouched.
            endpoints.MapMcp(Mcp.Docs.McpDocsEndpoint.Path)
                .AllowAnonymous()
                .RequireRateLimiting(Mcp.Docs.McpDocsEndpoint.RateLimitPolicy);

            // OpenAI's domain-verification token for the ChatGPT plugin directory; 404 unless
            // configured. See OpenAiAppsChallenge and docs/mcp-registry-listing.md.
            endpoints.MapOpenAiAppsChallenge();
        });

    }
}
