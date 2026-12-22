using Desk.Application.Abstractions;
using Desk.Application.Authorization;
using Desk.Application.Connectors;
using Desk.Application.Mapping;
using Desk.Application.Resilience;
using Desk.Application.Admin;
using Desk.Application.Analytics;
using Desk.Application.Attachments;
using Desk.Infrastructure.Attachments;
using Desk.Infrastructure.Authorization;
using Desk.Application.Sync;
using Desk.Application.Tickets;
using Desk.Infrastructure.Admin;
using Desk.Infrastructure.Analytics;
using Desk.Infrastructure.Connectors;
using Desk.Infrastructure.Persistence;
using Desk.Infrastructure.Tickets;
using Desk.PsaCore.Contracts;
using Desk.Infrastructure.Secrets;
using Desk.Infrastructure.Security;
using Desk.Infrastructure.Sync;
using Desk.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Desk.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddDeskInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        // Local mode runs with zero external dependencies (in-memory DB + secret store) for a
        // no-Docker demo. Otherwise, connect to Postgres as usual.
        var localMode = config.GetValue("LocalMode:Enabled", false);
        if (localMode)
        {
            // Persist local-demo data to a SQLite file so connections, tickets and mappings survive
            // restarts. Schema is created via EnsureCreated (no migrations) — delete the file if the
            // entity model changes. Path is configurable; defaults to desk-local.db in the run dir.
            var sqlitePath = config.GetValue<string>("LocalMode:SqlitePath") ?? "desk-local.db";
            services.AddDbContext<DeskDbContext>(o => o.UseSqlite($"Data Source={sqlitePath}"));
        }
        else
        {
            var connectionString = config.GetConnectionString("Postgres")
                ?? Environment.GetEnvironmentVariable("DESK_DB_CONNECTION")
                ?? throw new InvalidOperationException("No Postgres connection string configured (ConnectionStrings:Postgres).");
            services.AddDbContext<DeskDbContext>(o =>
                o.UseNpgsql(connectionString, npg => npg.MigrationsAssembly(typeof(DeskDbContext).Assembly.FullName)));
        }

        services.AddSingleton(TimeProvider.System);

        // One TenantContext instance per scope, exposed under both interfaces.
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<ISettableTenantContext>(sp => sp.GetRequiredService<TenantContext>());

        if (localMode)
        {
            // File-backed so credentials persist with the SQLite DB across restarts (local only).
            var secretsPath = config.GetValue<string>("LocalMode:SecretsPath") ?? "desk-local-secrets.json";
            services.AddSingleton<ISecretStore>(_ => new FileSecretStore(secretsPath));
        }
        else
        {
            AddSecretStore(services, config);
        }

        // Integration framework (Phase 3)
        services.AddSingleton<IMappingEngine, MappingEngine>();
        services.AddSingleton<IResilientExecutor>(_ => new ResilientExecutor());
        services.AddScoped<ISyncEventStore, SyncEventStore>();
        services.AddScoped<IConnectorResolver, ConnectorResolver>();
        services.AddScoped<IConnectionSyncRunner, ConnectionSyncRunner>();
        services.AddScoped<ISyncRequestService, Desk.Infrastructure.Sync.SyncRequestService>();
        services.AddScoped<Desk.Infrastructure.Sync.RequestedSyncRunner>();
        services.AddScoped<Desk.Application.Admin.ISyncHealthService, Desk.Infrastructure.Admin.SyncHealthService>();

        // Sync engine + real connectors (Phases 4-5)
        services.AddScoped<ITicketSyncService, TicketSyncService>();
        services.AddHttpClient();
        // Microsoft 365 mail (token + sendMail). Fixed Microsoft hosts, so no egress guard is needed.
        services.AddHttpClient(Email.GraphMailSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
        // One budget of provider calls per connection, shared by everything in this process that
        // talks to that connection.
        services.AddSingleton(sp => new ConnectionThrottle(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new ProviderHttpClients(
            sp.GetRequiredService<IHttpMessageHandlerFactory>(),
            sp.GetRequiredService<ConnectionThrottle>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>() ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));
        services.AddScoped<IConnectorFactory, AutotaskConnectorFactory>();
        services.AddScoped<IConnectorFactory, ConnectWiseConnectorFactory>();

        services.AddSingleton(Security.ConnectorEndpointPolicy.From(config));

        // SSRF egress guard on connector HttpClients (blocks private/reserved hosts). On unless this
        // is local mode or the operator says otherwise - see EgressGuard.IsEnabled. The API and the
        // worker both come through here, so neither can be left out by a missing setting.
        if (EgressGuard.IsEnabled(config))
        {
            var allowed = EgressGuard.AllowedHosts(config);
            services.AddTransient(_ => new EgressGuard(allowed));
            foreach (var client in new[] { "autotask", "connectwise" })
                services.AddHttpClient(client)
                    .ConfigurePrimaryHttpMessageHandler(() => EgressGuard.PinnedHandler(allowed))
                    .AddHttpMessageHandler(sp => sp.GetRequiredService<EgressGuard>());
        }

        // Assistant: one model per provider, the tenant's settings choose. Each HttpClient is named
        // and its address fixed in code, so neither can be pointed at some other host by
        // configuration. The names keep the two clients' settings apart.
        services.AddHttpClient<Desk.Application.Assistant.IAssistantModel, Desk.Infrastructure.Assistant.GeminiModel>("assistant-gemini", c =>
        {
            c.BaseAddress = new Uri("https://generativelanguage.googleapis.com/");
            c.Timeout = TimeSpan.FromSeconds(45);
        });
        // Claude thinks before it answers, so it is given longer.
        services.AddHttpClient<Desk.Application.Assistant.IAssistantModel, Desk.Infrastructure.Assistant.ClaudeModel>("assistant-claude", c =>
        {
            c.BaseAddress = new Uri(Desk.Infrastructure.Assistant.ClaudeModel.ApiBase);
            c.Timeout = TimeSpan.FromSeconds(90);
        });
        services.AddScoped<Desk.Application.Assistant.IAssistantService, Desk.Infrastructure.Assistant.AssistantService>();

        // Client portal (Phase 6)
        services.AddScoped<IClientAccessResolver, ClientAccessResolver>();
        services.AddScoped<IProfileService, ProfileService>();
        services.AddScoped<ITicketReadService, TicketReadService>();
        services.AddScoped<Desk.Application.Tickets.ITicketFollowerService, Tickets.TicketFollowerService>();
        services.AddScoped<Desk.Application.Tickets.ISatisfactionService, Tickets.SatisfactionService>();
        services.AddScoped<Tickets.TicketStatusWriter>();
        services.AddScoped<Desk.Application.Tickets.ITicketDueDateService, Tickets.TicketDueDateService>();
        services.AddScoped<Desk.Application.Tickets.IApprovalService, Tickets.ApprovalService>();
        services.AddScoped<Desk.Application.Tickets.ITicketDeviceService, Tickets.TicketDeviceService>();
        services.AddScoped<Desk.Application.Knowledge.IKnowledgeBaseService, Knowledge.KnowledgeBaseService>();
        services.AddScoped<Desk.Application.Notifications.IPushService, Notifications.PushService>();
        services.AddScoped<Desk.Application.Notifications.IPushScanner, Notifications.PushScanner>();
        services.AddScoped<Desk.Application.Notifications.IPushDelivery, Notifications.PushDelivery>();
        // Push always goes through the egress guard, whatever the connector setting: the address is one
        // a browser supplied, and the allowlist in PushEndpoints is the first check, not the only one.
        services.AddHttpClient(Notifications.PushDelivery.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
            .AddHttpMessageHandler(() => new Security.EgressGuard(new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        services.AddScoped<Desk.Application.Tickets.ITicketViewService, Tickets.TicketViewService>();
        services.AddScoped<ITicketCommandService, TicketCommandService>();
        services.AddScoped<IEffectivePermissionService, EffectivePermissionService>();
        services.AddScoped<ITicketScopeQuery, TicketScopeQuery>();
        services.AddScoped<ITicketHistoryService, TicketHistoryService>();
        services.AddScoped<ITicketReviewService, TicketReviewService>();
        services.AddScoped<ITicketLinkService, TicketLinkService>();
        // Workforce: working schedules and skills. Behind its own switch, off unless configured.
        services.AddScoped<Workforce.WorkforceAccess>();
        services.AddScoped<Desk.Application.Workforce.IWorkScheduleService, Workforce.WorkScheduleService>();
        services.AddScoped<Desk.Application.Workforce.ISkillService, Workforce.SkillService>();
        services.AddScoped<Desk.Application.Workforce.ICapacityService, Workforce.CapacityService>();
        services.AddScoped<Desk.Application.Workforce.ICapacityExceptionService, Workforce.CapacityExceptionService>();
        // Planned work: allocations read by the capacity engine, the plan itself, and the gate that
        // serializes changes to one person's plan.
        services.AddScoped<Desk.Application.Workforce.IWorkAllocationReader, Workforce.WorkAllocationReader>();
        services.AddScoped<Workforce.PlanningGate>();
        services.AddScoped<Desk.Application.Workforce.IWorkPlanService, Workforce.WorkPlanService>();
        services.AddScoped<Desk.Application.Workforce.IWorkTimeService, Workforce.WorkTimeService>();
        services.AddScoped<Desk.Application.Workforce.IWorkforceAnalyticsService, Workforce.WorkforceAnalyticsService>();
        // Management insights and the report center are the same service: one load, one set of definitions.
        services.AddScoped<Desk.Application.Workforce.IWorkforceInsightsService, Workforce.WorkforceAnalyticsService>();
        services.AddScoped<Desk.Application.Workforce.IWorkforceReportService, Workforce.WorkforceAnalyticsService>();
        services.AddScoped<Tickets.TicketTimeWriter>();
        services.AddScoped<Desk.Application.Workforce.IWorkAllocationReleaser, Workforce.WorkAllocationReleaser>();
        services.AddSingleton<Desk.Application.Workforce.IWorkAllocationReleaseRunner, Workforce.WorkAllocationReleaseRunner>();
        services.AddSingleton(new Desk.Application.Workforce.WorkforceFeatureOptions
        {
            Enabled = config.GetValue("Features:Workforce", false),
        });

        // Client control panel (CP-1 → CP-4 + reports)
        services.AddScoped<Desk.Application.ControlPanel.IControlPanelService, Desk.Infrastructure.ControlPanel.ControlPanelService>();
        services.AddScoped<Desk.Application.ControlPanel.IAccountSettingsService, Desk.Infrastructure.ControlPanel.AccountSettingsService>();
        services.AddScoped<Desk.Application.ControlPanel.IDeviceSyncService, Desk.Infrastructure.ControlPanel.DeviceSyncService>();
        // Email is off until the operator sets Email__Smtp__Host and Email__Smtp__From on the server;
        // until then report runs say "not configured" instead of claiming a send.
        // An organization's own account (entered on Integration Health) wins over this server fallback.
        services.AddSingleton(new Desk.Infrastructure.Email.SmtpOptions
        {
            Host = config["Email:Smtp:Host"], Port = config.GetValue("Email:Smtp:Port", 587),
            Username = config["Email:Smtp:Username"], Password = config["Email:Smtp:Password"],
            From = config["Email:Smtp:From"], FromName = config["Email:Smtp:FromName"] is { Length: > 0 } n ? n : "PioManage",
            Security = config["Email:Smtp:Security"] is { Length: > 0 } sec ? sec : "StartTls",
            BlockPrivateHosts = EgressGuard.IsEnabled(config),
        });
        services.AddScoped<Desk.Application.Common.IEmailSender, Desk.Infrastructure.Email.SmtpEmailSender>();
        // Invitations and password resets: links the portal mails, a user the portal makes at the
        // identity provider once the link is used. The admin client is a confidential client of
        // the realm with manage-users; without its secret, links can be made but not accepted.
        services.AddSingleton(new Desk.Infrastructure.Email.PortalOptions
        {
            PublicUrl = config["Portal:PublicUrl"] is { Length: > 0 } portalUrl ? portalUrl
                : config["Attachments:PublicBaseUrl"] is { Length: > 0 } attachmentsUrl ? attachmentsUrl : "http://localhost:3000",
        });
        services.AddSingleton(new Desk.Infrastructure.Identity.KeycloakAdminOptions
        {
            Authority = config["Keycloak:Authority"],
            ClientId = config["Keycloak:AdminClientId"] is { Length: > 0 } adminClient ? adminClient : "desk-admin",
            ClientSecret = config["Keycloak:AdminClientSecret"],
        });
        services.AddHttpClient(Desk.Infrastructure.Identity.KeycloakAdminClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
        services.AddScoped<Desk.Application.Identity.IKeycloakAdmin, Desk.Infrastructure.Identity.KeycloakAdminClient>();
        services.AddSingleton(Desk.Application.Identity.SignInInvitationPolicy.Default);
        services.AddScoped<Desk.Infrastructure.Email.TemplateMailer>();
        services.AddScoped<Desk.Application.Identity.IInvitationService, Desk.Infrastructure.Identity.InvitationService>();
        services.AddScoped<Desk.Application.Identity.IEmailTemplateService, Desk.Infrastructure.Email.EmailTemplateService>();
        services.AddSingleton<Desk.Infrastructure.Identity.InvitationReminderRunner>();
        services.AddScoped<Desk.Infrastructure.Tickets.TicketFollowerNotifier>();
        services.AddScoped<Desk.Infrastructure.Tickets.TicketAssignmentNotifier>();
        services.AddScoped<Desk.Application.Boards.ILocalClientService, Desk.Infrastructure.Boards.LocalClientService>();
        services.AddSingleton<Desk.Infrastructure.Tickets.TicketFollowerNotifyRunner>();
        services.AddScoped<Desk.Application.Common.IEmailSettingsService, Desk.Infrastructure.Email.EmailSettingsService>();
        services.AddScoped<Desk.Application.ControlPanel.IReportDelivery, Desk.Infrastructure.Email.EmailReportDelivery>();
        services.AddScoped<Desk.Application.ControlPanel.IScheduledReportRunner, Desk.Infrastructure.ControlPanel.ScheduledReportRunner>();
        // MSP staff reports (technician productivity, client QBRs)
        services.AddScoped<Desk.Infrastructure.Reporting.TechnicianReportBuilder>();
        services.AddScoped<Desk.Infrastructure.Reporting.ClientQbrBuilder>();
        services.AddScoped<Desk.Infrastructure.Reporting.IStaffReportContent, Desk.Infrastructure.Reporting.StaffReportContent>();
        services.AddScoped<Desk.Infrastructure.Reporting.StaffReportGenerator>();
        services.AddScoped<Desk.Application.Reporting.IStaffReportService, Desk.Infrastructure.Reporting.StaffReportService>();
        services.AddSingleton<Desk.Application.Reporting.IStaffReportRunner, Desk.Infrastructure.Reporting.StaffReportRunner>();
        services.AddScoped<Desk.Application.ControlPanel.IClientContentService, Desk.Infrastructure.ControlPanel.ClientContentService>();

        // Analytics (Phase 7)
        services.AddSingleton<IProductivityScorer, ProductivityScorer>();
        services.AddScoped<ITechnicianMetricsService, TechnicianMetricsService>();

        // Attachments (validate -> scan -> quarantine/store -> signed URL)
        services.AddSingleton(new AttachmentStorageOptions
        {
            SigningKey = config["Attachments:SigningKey"] ?? "dev-attachment-signing-key",
            PublicBaseUrl = config["Attachments:PublicBaseUrl"] ?? "http://localhost:5080",
        });
        services.AddSingleton(new AttachmentPolicy());
        // Disk-backed whenever a path is configured (a mounted volume in deployment), so attachment
        // bytes survive restarts. In-memory is the last resort only — a portal that silently loses
        // every file on redeploy is not a testing environment, it is a trap.
        var blobRoot = localMode
            ? config.GetValue<string>("LocalMode:AttachmentsPath") ?? "desk-local-files"
            : config.GetValue<string>("Attachments:StoragePath");
        if (!string.IsNullOrWhiteSpace(blobRoot))
            services.AddSingleton<IObjectStorage>(sp => new FileObjectStorage(
                sp.GetRequiredService<AttachmentStorageOptions>(), sp.GetRequiredService<TimeProvider>(), blobRoot));
        else
            services.AddSingleton<IObjectStorage, InMemoryObjectStorage>();
        services.AddSingleton<IMalwareScanner, HeuristicMalwareScanner>();
        services.AddScoped<IAttachmentService, AttachmentService>();

        // Administration (Phase 8)
        services.AddScoped<IAuditWriter, AuditWriter>();
        services.AddSingleton<IConnectionFieldCache, ConnectionFieldCache>();
        services.AddScoped<IConnectionAdminService, ConnectionAdminService>();
        services.AddScoped<IMappingAdminService, MappingAdminService>();
        services.AddScoped<IClassificationMappingService, ClassificationMappingService>();
        services.AddScoped<IClientCompanyAccessService, ClientCompanyAccessService>();
        // Asked through the connection service, which knows how to reach a connection still in setup.
        services.AddScoped<ICustomFieldSource>(sp => (ConnectionAdminService)sp.GetRequiredService<IConnectionAdminService>());
        services.AddScoped<ICustomFieldService, CustomFieldService>();
        services.AddScoped<IJobMonitorService, JobMonitorService>();
        services.AddScoped<IIntegrationHealthService, IntegrationHealthService>();
        services.AddScoped<IAttentionService, AttentionService>();
        services.AddSingleton<IAttentionDigestRunner, AttentionDigestRunner>();
        services.AddScoped<ITicketResyncService, Sync.TicketResyncService>();
        // Changes that could not be given to a PSA when they were made: kept, and tried again.
        services.AddScoped<Sync.OutboundQueue>(sp => new Sync.OutboundQueue(
            sp.GetRequiredService<DeskDbContext>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IAuditWriter>()));
        services.AddScoped<Sync.OutboundProcessor>();
        services.AddSingleton<Sync.OutboundRunner>();
        // One switch over the whole internal-boards feature; see BoardFeatureOptions for why.
        services.AddSingleton(new Desk.Application.Boards.BoardFeatureOptions
        {
            InternalBoards = config.GetValue("Features:InternalBoards", true),
        });
        services.AddScoped<Desk.Application.Boards.IBoardService, Boards.BoardService>();
        services.AddScoped<Desk.Application.Boards.ISlaPlanService, Boards.SlaPlanService>();
        services.AddScoped<Desk.Application.Boards.IRecurringTicketService, Boards.RecurringTicketService>();
        services.AddSingleton<Desk.Application.Boards.IRecurringTicketRunner, Boards.RecurringTicketRunner>();
        services.AddSingleton<Desk.Application.ControlPanel.IDeviceSyncRunner, Desk.Infrastructure.ControlPanel.DeviceSyncRunner>();
        services.AddSingleton<Desk.Application.Notifications.IPushRunner, Desk.Infrastructure.Notifications.PushRunner>();
        services.AddScoped<Desk.Application.Boards.ICannedResponseService, Boards.CannedResponseService>();
        services.AddScoped<Desk.Application.Boards.ITicketTaskService, Tickets.TicketTaskService>();
        services.AddScoped<Desk.Application.Boards.IInternalTicketService, Boards.InternalTicketService>();
        services.AddScoped<Desk.Application.Boards.IAlertSourceService, Boards.AlertSourceService>();
        services.AddScoped<Desk.Application.Boards.IAlertIntakeService, Boards.AlertIntakeService>();
        services.AddScoped<IAuditQueryService, AuditQueryService>();
        services.AddScoped<IUserAdminService, UserAdminService>();
        services.AddScoped<ITechnicianProvisioningService, TechnicianProvisioningService>();
        services.AddScoped<Desk.Application.Analytics.IActivityRecorder, Desk.Infrastructure.Analytics.ActivityRecorder>();
        services.AddScoped<Desk.Application.Analytics.IClientWorkloadService, Desk.Infrastructure.Analytics.ClientWorkloadService>();
        services.AddScoped<Desk.Application.Analytics.IPortalCoverageService, Desk.Infrastructure.Analytics.PortalCoverageService>();
        services.AddScoped<Desk.Application.Analytics.IActivityRollupService, Desk.Infrastructure.Analytics.ActivityRollupService>();
        services.AddScoped<IRoleAdminService, RoleAdminService>();
        // Retention for public enquiries. The default matches what the privacy policy publishes;
        // setting it to 0 keeps them forever, and then the policy has to say so.
        services.AddSingleton(new Application.Marketing.EnquiryRetentionPolicy
        {
            Months = config.GetValue("Enquiries:RetentionMonths", 24),
        });
        services.AddScoped<Application.Marketing.IEnquiryService, Marketing.EnquiryService>();

        return services;
    }

    private static void AddSecretStore(IServiceCollection services, IConfiguration config)
    {
        var encryptionKey = config["Secrets:EncryptionKey"];

        if (!string.IsNullOrWhiteSpace(encryptionKey))
        {
            var options = new SecretEncryptionOptions { Key = encryptionKey };
            // Constructed eagerly so a malformed key fails at startup, not on the first credential
            // write or read.
            services.AddSingleton(new SecretCipher(options));
            // Depends on the scoped DbContext, so this registration must be scoped too.
            services.AddScoped<ISecretStore, EncryptedDbSecretStore>();
        }
        else
        {
            // Dev/test fallback. Production startup asserts a real store is configured.
            services.AddSingleton<ISecretStore, InMemorySecretStore>();
        }
    }
}
