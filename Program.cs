/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 *
 * BareProx is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * BareProx is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
 */

using BareProx.Data;
using BareProx.Models;
using BareProx.Repositories;
using BareProx.Services;
using BareProx.Services.Background;
using BareProx.Services.Backup;
using BareProx.Services.Interceptors;
using BareProx.Services.Jobs;
using BareProx.Services.Logging;
using BareProx.Services.Migration;
using BareProx.Services.Netapp;
using BareProx.Services.Notifications;
using BareProx.Services.Proxmox;
using BareProx.Services.Proxmox.Authentication;
using BareProx.Services.Proxmox.Helpers;
using BareProx.Services.Proxmox.Ops;
using BareProx.Services.Proxmox.Restore;
using BareProx.Services.Proxmox.Snapshots;
using BareProx.Services.Restore;
using BareProx.Services.Security;
using BareProx.Services.Updates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Linq;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.File.Archive;
using System.IO.Compression;
using System.Security.Cryptography;
using DbConfigModel = BareProx.Models.DatabaseConfigModels;

// Keep local account recovery out of the web-host command-line configuration.
var localAccountRecovery = LocalAccountRecovery.IsRequested(args);
var builder = WebApplication.CreateBuilder(localAccountRecovery ? Array.Empty<string>() : args);

// ============================================================================
// Paths
// ============================================================================
var persistentPath = Path.Combine("/config"); // JSON configs
var dataPath = Path.Combine("/data");         // DB files
var logFolder = Path.Combine(persistentPath, "Logs");

Directory.CreateDirectory(persistentPath);
Directory.CreateDirectory(dataPath);
Directory.CreateDirectory(logFolder);

// ============================================================================
// Serilog + log compression
// ============================================================================
static void CompressStaleLogs(string folder)
{
    var today = DateTime.UtcNow.Date;

    foreach (var path in Directory.EnumerateFiles(folder, "log-*.txt", SearchOption.TopDirectoryOnly))
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            continue;

        var stem = Path.GetFileNameWithoutExtension(name);
        var datePart = stem.Replace("log-", "");

        if (!(DateTime.TryParse(datePart, out var parsed) ||
              DateTime.TryParseExact(datePart, "yyyyMMdd", null,
                  System.Globalization.DateTimeStyles.None, out parsed)))
            continue;

        if (parsed.Date >= today)
            continue;

        var gzPath = Path.Combine(folder, name + ".gz");
        if (File.Exists(gzPath))
        {
            try { File.Delete(path); } catch { }
            continue;
        }

        try
        {
            using var src = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var dst = File.Create(gzPath);
            using var gz = new GZipStream(dst, CompressionLevel.Optimal, leaveOpen: true);
            src.CopyTo(gz);
        }
        catch
        {
            continue;
        }

        try { File.Delete(path); } catch { }
    }
}

CompressStaleLogs(logFolder);

// ============================================================================
// Ensure base config files exist
// ============================================================================
var appSettingsPath = Path.Combine(persistentPath, "appsettings.json");
var dbConfigPath = Path.Combine(persistentPath, "DatabaseConfig.json");

if (!File.Exists(appSettingsPath))
{
    File.WriteAllText(appSettingsPath,
    """
    {
      "Logging": {
        "LogLevel": {
          "Default": "Information",
          "Microsoft": "Information",
          "Microsoft.EntityFrameworkCore": "Warning",
          "Microsoft.AspNetCore": "Warning",
          "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
        }
      },
      "ConfigSettings": {
        "TimeZoneWindows": "W. Europe Standard Time",
        "TimeZoneIana": "Europe/Berlin"
      },
      "AllowedHosts": "*",
      "CertificateOptions": {
        "OutputFolder": "/config/certs",
        "PfxFileName": "selfsigned.pfx",
        "PfxPassword": "changeit",
        "SubjectName": "CN=localhost",
        "ValidDays": 365
      },
      "BackupThrottles": {
        "MaxParallelVmStatus": 12,
        "MaxParallelProxmoxSnapshotCreates": 4,
        "MaxParallelProxmoxSnapshotDeletes": 2,
        "DelayBetweenDeletesMs": 1500,
        "MaxParallelPerNodeSnapshotCreate": 2,
        "MaxParallelPerNodeSnapshotDelete": 1,
        "ProxmoxSnapshotWaitTimeoutMinutes": 30,
        "CleanupBudgetMinutes": 30,
        "OntapCloneWaitTimeoutMinutes": 240
      },
      "Restore": {
        "OrphanOwnershipScanTimeoutMinutes": 15
      }
    }
    """);
}

if (!File.Exists(dbConfigPath))
{
    File.WriteAllText(dbConfigPath,
    """
    {
      "DatabaseConfig": {
        "DbType": "",
        "DbServer": "",
        "DbName": "",
        "DbUser": "",
        "DbPassword": ""
      }
    }
    """);
}

// ============================================================================
// Configuration sources
// ============================================================================
builder.Configuration
    .AddJsonFile(appSettingsPath, optional: true, reloadOnChange: true)
    .AddJsonFile(dbConfigPath, optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

var systemLogSettings = new SystemLogSettings(
    Path.Combine(persistentPath, "SystemLogging.json"),
    builder.Configuration.GetValue<bool>("Logging:IncludeExceptionStackTraces"));
var systemLog = new LiveSystemLog();
builder.Services.AddSingleton(systemLogSettings);
builder.Services.AddSingleton(systemLog);
builder.Services.AddSingleton(new SystemLogFiles(logFolder));

const string logTemplate = "[{Timestamp:yyyy-MM-dd HH:mm:ss zzz} {Level}] [{SourceContext:l}] {Message:lj}{ExceptionSummary:l}{NewLine}";

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    // Keep diagnostics available in the bounded live viewer. Apply the output
    // threshold downstream so the viewer can still show recent diagnostics.
    // HTTP API metadata is recorded by HttpApiLog. Keep verbose built-in
    // HTTP/ASP.NET/EF categories out of the default framework capture.
    .MinimumLevel.Verbose()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .MinimumLevel.Override("BareProx", LogEventLevel.Verbose)
    .Filter.ByExcluding(entry =>
        entry.MessageTemplate.Text == "Unable to connect to the browser tools WebSocket provider." &&
        entry.Properties.TryGetValue("SourceContext", out var source) &&
        source is ScalarValue { Value: "Microsoft.AspNetCore.Watch.BrowserRefresh.BrowserToolsForwarder" })
    .Enrich.FromLogContext()
    .Enrich.WithProperty("SourceContext", "BareProx")
    .Enrich.With(new ExceptionSummaryEnricher(systemLogSettings))
    .WriteTo.Sink(systemLog)
    .WriteTo.Logger(output => output
        .Filter.ByIncludingOnly(systemLogSettings.ShouldWriteOutput)
        .WriteTo.Console(outputTemplate: logTemplate)
        .WriteTo.File(
            path: Path.Combine(logFolder, "log-.txt"),
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 50 * 1024 * 1024,
            rollOnFileSizeLimit: true,
            retainedFileCountLimit: 60,
            retainedFileTimeLimit: TimeSpan.FromDays(30),
            shared: false,
            hooks: new ArchiveHooks(CompressionLevel.Optimal, logFolder),
            outputTemplate: logTemplate))
    .CreateLogger();

using var httpApiLog = new HttpApiLog();
builder.Host.UseSerilog();

// Serilog's 30-day retention does not see the .txt.gz files produced by
// ArchiveHooks. Prune those separately on startup and once per day.
// This never visits the independent audit archive directory.
builder.Services.AddHostedService(sp => new SystemLogArchiveCleanupService(
    logFolder, sp.GetRequiredService<ILogger<SystemLogArchiveCleanupService>>()));

if (systemLogSettings.ReadError)
    Log.Warning("Could not load SystemLogging.json. Default system logging settings are active.");

builder.Services.Configure<ConfigSettings>(
    builder.Configuration.GetSection("ConfigSettings"));

builder.Services.Configure<CertificateOptions>(
    builder.Configuration.GetSection("CertificateOptions"));

builder.Services.AddSingleton<CertificateService>();

// ============================================================================
// DB Config & Encryption key bootstrap
// ============================================================================
var rawDbCfg = builder.Configuration
    .GetSection("DatabaseConfig")
    .Get<DbConfigModel>() ?? new DbConfigModel();

bool isConfigured =
    !string.IsNullOrWhiteSpace(rawDbCfg.DbType) &&
    !string.IsNullOrWhiteSpace(rawDbCfg.DbName) &&
    (rawDbCfg.DbType.Equals("Sqlite", StringComparison.OrdinalIgnoreCase) ||
     (!string.IsNullOrWhiteSpace(rawDbCfg.DbServer) &&
      !string.IsNullOrWhiteSpace(rawDbCfg.DbUser) &&
      !string.IsNullOrWhiteSpace(rawDbCfg.DbPassword)));

builder.Services.Configure<DbConfigModel>(
    builder.Configuration.GetSection("DatabaseConfig"));

var encSection = builder.Configuration.GetSection("Encryption");
var existingKey = encSection.GetValue<string>("Key");

if (string.IsNullOrWhiteSpace(existingKey))
{
    var keyBytes = RandomNumberGenerator.GetBytes(24);
    var newKey = Base64UrlEncoder.Encode(keyBytes);

    encSection["Key"] = newKey;

    var json = File.Exists(appSettingsPath)
        ? File.ReadAllText(appSettingsPath)
        : "{}";

    var settings = JObject.Parse(json);
    var encObj = (settings["Encryption"] as JObject)
                 ?? (JObject)(settings["Encryption"] = new JObject());

    encObj["Key"] = newKey;

    File.WriteAllText(appSettingsPath, settings.ToString(Newtonsoft.Json.Formatting.Indented));
}

// ============================================================================
// Services registration
// ============================================================================
// Store the ASP.NET Core key ring outside the container filesystem and
// encrypt new ring keys using a separate durable private certificate.
// Keep default application isolation to decrypt cookies from earlier versions.
BareProxDataProtection.Configure(builder.Services, dataPath, persistentPath,
    encSection.GetValue<string>("Key") ?? throw new InvalidOperationException("Missing persistent encryption key."));
builder.Services.AddSingleton<IEncryptionService, EncryptionService>();

// The first-run /Setup/Config flow has no database or Identity services.
// Every service that requires a database-backed constructor must remain
// inside the configured-only registration branch.
if (isConfigured)
{
    builder.Services.AddScoped<VCenterSettingsStore>();

    // Shared interceptor for SQLite connections
    builder.Services.AddSingleton<WalOnOpenConnectionInterceptor>();
    builder.Services.AddSingleton<MigrationSystemLog>();

    // ---------------- Main ApplicationDbContext ----------------
    builder.Services.AddDbContextPool<ApplicationDbContext>((sp, opts) =>
    {
        opts.AddInterceptors(sp.GetRequiredService<MigrationSystemLog>());
        var cfg = sp.GetRequiredService<IOptionsMonitor<DbConfigModel>>().CurrentValue;
        var encSvc = sp.GetRequiredService<IEncryptionService>();

        if (cfg.DbType?.Equals("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            var dbPath = Path.Combine(dataPath, $"{cfg.DbName}.db");
            var connStr = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";
            opts.UseSqlite(connStr, sqliteOpts =>
            {
                sqliteOpts.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName);
            });
            opts.AddInterceptors(sp.GetRequiredService<WalOnOpenConnectionInterceptor>());
        }
        else
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = cfg.DbServer,
                InitialCatalog = cfg.DbName,
                UserID = cfg.DbUser,
                Password = encSvc.Decrypt(cfg.DbPassword),
                MultipleActiveResultSets = true,
                TrustServerCertificate = true
            };
            opts.UseSqlServer(csb.ConnectionString);
        }
    });

    builder.Services.AddPooledDbContextFactory<ApplicationDbContext>((sp, opts) =>
    {
        opts.AddInterceptors(sp.GetRequiredService<MigrationSystemLog>());
        var cfg = sp.GetRequiredService<IOptionsMonitor<DbConfigModel>>().CurrentValue;
        var encSvc = sp.GetRequiredService<IEncryptionService>();

        if (cfg.DbType?.Equals("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            var dbPath = Path.Combine(dataPath, $"{cfg.DbName}.db");
            var connStr = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";
            opts.UseSqlite(connStr, sqliteOpts =>
            {
                sqliteOpts.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName);
            });
            opts.AddInterceptors(sp.GetRequiredService<WalOnOpenConnectionInterceptor>());
        }
        else
        {
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = cfg.DbServer,
                InitialCatalog = cfg.DbName,
                UserID = cfg.DbUser,
                Password = encSvc.Decrypt(cfg.DbPassword),
                MultipleActiveResultSets = true,
                TrustServerCertificate = true
            };
            opts.UseSqlServer(csb.ConnectionString);
        }
    });

    // ---------------- MigrationDbContext--------
    if (rawDbCfg.DbType?.Equals("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
    {
        var migrationDbPath = Path.Combine(dataPath, "bareprox_migration.db");
        var migrationConnStr = $"Data Source={migrationDbPath};Mode=ReadWriteCreate;Cache=Shared";
        builder.Services.AddDbContextFactory<MigrationDbContext>((sp, opts) =>
        {
            opts.UseSqlite(migrationConnStr);
            opts.AddInterceptors(sp.GetRequiredService<MigrationSystemLog>());
            opts.AddInterceptors(sp.GetRequiredService<WalOnOpenConnectionInterceptor>());
        });
        builder.Services.AddScoped<MigrationDatabaseProvisioner>();
        builder.Services.AddScoped<MigrationDatabaseStagingService>();
        builder.Services.AddScoped<MigrationDatabaseCutoverCoordinator>();
    }

    // ---------------- QueryDbContext -> /data/bareprox_query.db --------------
    var queryDbPath = Path.Combine(dataPath, "bareprox_query.db");
    var queryConnStr = $"Data Source={queryDbPath};Mode=ReadWriteCreate;Cache=Shared";

    builder.Services.AddDbContextPool<QueryDbContext>((sp, opts) =>
    {
        opts.UseSqlite(queryConnStr, sqliteOpts =>
        {
            sqliteOpts.MigrationsAssembly(typeof(QueryDbContext).Assembly.FullName);
        });
        opts.AddInterceptors(sp.GetRequiredService<WalOnOpenConnectionInterceptor>());
    });

    builder.Services.AddPooledDbContextFactory<QueryDbContext>((sp, opts) =>
    {
        opts.UseSqlite(queryConnStr, sqliteOpts =>
        {
            sqliteOpts.MigrationsAssembly(typeof(QueryDbContext).Assembly.FullName);
        });
        opts.AddInterceptors(sp.GetRequiredService<WalOnOpenConnectionInterceptor>());
    });

    // DbFactory convenience wrapper
    builder.Services.AddSingleton<IDbFactory, DbFactory>();
    builder.Services.AddSingleton<IQueryDbFactory, QueryDbFactory>();

    // Identity + EF
    builder.Services.AddDatabaseDeveloperPageExceptionFilter();

    builder.Services.AddDefaultIdentity<IdentityUser>(opts =>
    {
        opts.SignIn.RequireConfirmedAccount = false;
        // The operator-managed security policy lives in the existing
        // persistent /config/appsettings.json. A restart activates changes.
        var security = builder.Configuration.GetSection("IdentitySecurity");
        opts.Password.RequiredLength = Math.Clamp(
            security.GetValue<int?>("RequiredLength") ?? opts.Password.RequiredLength, 6, 128);
        opts.Password.RequiredUniqueChars = Math.Clamp(
            security.GetValue<int?>("RequiredUniqueChars") ?? opts.Password.RequiredUniqueChars,
            1, opts.Password.RequiredLength);
        opts.Password.RequireDigit = security.GetValue<bool?>("RequireDigit") ?? opts.Password.RequireDigit;
        opts.Password.RequireLowercase = security.GetValue<bool?>("RequireLowercase") ?? opts.Password.RequireLowercase;
        opts.Password.RequireUppercase = security.GetValue<bool?>("RequireUppercase") ?? opts.Password.RequireUppercase;
        opts.Password.RequireNonAlphanumeric = security.GetValue<bool?>("RequireNonAlphanumeric") ??
            opts.Password.RequireNonAlphanumeric;
        opts.Lockout.MaxFailedAccessAttempts = Math.Clamp(
            security.GetValue<int?>("MaxFailedAccessAttempts") ?? opts.Lockout.MaxFailedAccessAttempts, 1, 50);
        opts.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(Math.Clamp(
            security.GetValue<int?>("DefaultLockoutMinutes") ??
                (int)opts.Lockout.DefaultLockoutTimeSpan.TotalMinutes, 1, 1440));
        opts.Lockout.AllowedForNewUsers = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>();

    // Password resets and account security-stamp changes invalidate existing
    // Identity cookies on the next request rather than after the default
    // validation delay. Live RBAC permissions are checked independently.
    builder.Services.Configure<SecurityStampValidatorOptions>(options =>
        options.ValidationInterval = TimeSpan.Zero);
    var guiIdleTimeout = TimeSpan.FromMinutes(
        GuiSessionActivity.ReadConfiguredTimeoutMinutes(builder.Configuration));
    builder.Services.AddSingleton(services => new GuiSessionActivity(
        services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), guiIdleTimeout));
    builder.Services.ConfigureApplicationCookie(GuiSessionActivity.ConfigureCookie);

    // --- Repositories & Domain Services ------------------------------------
    builder.Services.AddScoped<BareProx.Services.Features.IFeatureService, BareProx.Services.Features.FeatureService>();
    builder.Services.AddScoped<IBackupRepository, BackupRepository>();
    builder.Services.AddScoped<IBackupService, BackupService>();
    builder.Services.AddScoped<IJobService, JobService>();
    builder.Services.AddScoped<INetappAuthService, NetappAuthService>();
    builder.Services.AddScoped<INetappFlexCloneService, NetappFlexCloneService>();
    builder.Services.AddScoped<INetappExportNFSService, NetappExportNFSService>();
    builder.Services.AddScoped<INetappVolumeService, NetappVolumeService>();
    builder.Services.AddScoped<INetappSnapmirrorService, NetappSnapmirrorService>();
    builder.Services.AddScoped<INetappSnapshotService, NetappSnapshotService>();
    builder.Services.AddScoped<IProxmoxSnapChains, ProxmoxSnapChains>();
    builder.Services.AddScoped<ProxmoxService>();
    builder.Services.AddScoped<IProxmoxRestore, ProxmoxRestore>();
    builder.Services.AddScoped<IProxmoxAuthenticator, ProxmoxAuthenticator>();
    builder.Services.AddScoped<IProxmoxHelpersService, ProxmoxHelpersService>();
    builder.Services.AddScoped<IRestoreService, RestoreService>();
    builder.Services.AddScoped<IProxmoxFileScanner, ProxmoxFileScanner>();
    builder.Services.AddScoped<ManualVmPowerPreflight>();
    // Scoped migration-only persistence router. Runtime ownership stays with
    // ApplicationDbContext until the coordinated cutover is complete; shared
    // backup/restore and infrastructure configuration keep their own context.
    builder.Services.AddSingleton<MigrationStoreRoutingState>();
    builder.Services.AddScoped<MigrationStoreDbContext>();
    builder.Services.AddScoped<GuestVerificationStore>();
    builder.Services.AddSingleton<IMigrationQueueRunner, MigrationQueueRunner>();
    builder.Services.AddSingleton<BulkTemplateQueueJobs>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BulkTemplateQueueJobs>());
    builder.Services.AddScoped<MigrationSourceManifestService>();
    builder.Services.AddScoped<IStorageSnapshotCoordinator, StorageSnapshotCoordinator>();
    builder.Services.AddScoped<IMigrationExecutor, ProxmoxMigrationExecutor>();
    // Isolated ONTAP-native conversion services. No default migration behavior
    // changes until the future global/per-VM feature selection is enabled.
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2MigrationPipeline>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ProxmoxVmCreator>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2AutomatedImportCoordinator>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2CutoverService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeOntapCutoverSnapshotService>();
    builder.Services.AddHostedService<BareProx.Services.Migration.OntapNative.NativeOntapSnapshotCleanupWorker>();
    builder.Services.AddHostedService<BareProx.Services.Migration.MigrationSafetySnapshotRemoval>();
    builder.Services.AddHostedService<BareProx.Services.Migration.Planning.NativeSharedWaveSnapshotCleanupWorker>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2QueueReportService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2CutoverReportingFacade>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ProxmoxBootVerifier>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2WindowsFirstBootVerifier>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2LinuxGuestVerifier>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2GuestNetworkVerifier>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2MigrationExecutionFlow>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeVmwarePowerGuard>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ConnectedExecutionService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2AutomationHandoffService>();
    // Dormant native-only preparation and exclusive queue ownership services.
    // Scoped DI registration does NOT activate or select native migration;
    // the existing legacy automated controller and queue runner are unchanged.
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueReservationService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2DatabaseRunLeaseService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ExclusivePreShutdownGuard>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveNativeWorkflow>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2GuestOsAttestationService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2AuthenticatedVcenterSessionFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedSourceEvidenceService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedTargetEvidenceService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedGuestCredentialService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedMountEvidenceService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedWorkflowRequestFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedNativeOptionsFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedWorkflowRequestService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Queue.NativeQcow2QueuedWorkflowInputsFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueWorker>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2VmwareHardwareAttestationService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2ExclusiveQueueRecoveryInspector>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2LinuxGuestPreparationService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2LinuxAutomationHandoffService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2LinuxPreparationCoordinator>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2LinuxGracefulShutdownService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2WindowsGuestPrepProcessService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2WindowsGuestStagingService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeQcow2WindowsNativeCheckpointService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Storage.NativeOntapRestClientFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.Storage.NativeOntapControllerSessionFactory>();
    builder.Services.AddScoped<BareProx.Services.Migration.Planning.Templates.MigrationTemplateStore>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeRawMigrationPipeline>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeRawQueuedConversionService>();
            builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeRawCutoverCoordinator>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeAlternativeDiskExecutionService>();
    builder.Services.AddScoped<BareProx.Services.Migration.OntapNative.NativeManualDiskExecutionService>();
    builder.Services.AddScoped<VCenterVmStatusService>();
    builder.Services.AddScoped<BareProx.Services.Proxmox.Migration.IProxmoxMigration, BareProx.Services.Proxmox.Migration.ProxmoxMigration>();
    builder.Services.AddScoped<IProxmoxOpsService, ProxmoxOpsService>();
    builder.Services.AddSingleton<ProxmoxDatastoreUsageCache>();
    builder.Services.AddScoped<ProxmoxDatastoreUsageService>();
    builder.Services.AddScoped<DatastoreHistoryService>();
    builder.Services.AddScoped<IProxmoxSnapshotsService, ProxmoxSnapshotsService>();
    builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
    builder.Services.AddSingleton<SystemAlertService>();
    builder.Services.AddHostedService<SystemAlertService>(sp => sp.GetRequiredService<SystemAlertService>());
    builder.Services.AddSingleton<MigrationReportMailService>();
    builder.Services.AddMemoryCache();
    builder.Services.AddHttpClient(nameof(UpdateChecker));
    builder.Services.AddSingleton<IUpdateChecker, UpdateChecker>();
    builder.Services.AddScoped<IProxmoxClusterDiscoveryService, ProxmoxClusterDiscoveryService>();
    builder.Services.AddSingleton<INodeSnapshotGateManager, NodeSnapshotGateManager>();

    // Remote-API client
    builder.Services.AddSingleton<IRemoteApiClient, RemoteApiClient>();

    // HTTP clients (Proxmox + NetApp) with relaxed TLS
    builder.Services.AddHttpClient("ProxmoxClient")
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

    builder.Services.AddHttpClient("NetappClient")
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

    // Background processing
    builder.Services.AddSingleton<IBackgroundServiceQueue, BackgroundServiceQueue>();
    builder.Services.AddHostedService<QueuedBackgroundService>();
    builder.Services.AddHostedService<ScheduledBackupService>();
    builder.Services.AddHostedService<MigrationReportMailWorker>();
    builder.Services.AddHostedService<BareProx.Services.Migration.MigrationDistributedStopWatcher>();
    builder.Services.AddHostedService<BareProx.Services.Migration.MigrationStoppedJobReconciler>();
    builder.Services.AddHostedService<JanitorService>();
    builder.Services.AddSingleton<IProxmoxInventoryCache, ProxmoxInventoryCache>();

    builder.Services.AddSingleton<CollectionService>();
    builder.Services.AddSingleton<ICollectionService>(sp =>
        sp.GetRequiredService<CollectionService>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<CollectionService>());
    // One server-owned datastore scanner serves all Migration browsers.
    builder.Services.AddSingleton<MigrationCapabilityInventory>();
    builder.Services.AddHostedService<MigrationCapabilityRefreshWorker>();
    builder.Services.AddHostedService<MigrationMacInventoryWorker>();
    builder.Services.AddSingleton<MigrationDatastoreInventoryService>();
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<MigrationDatastoreInventoryService>());
}

// ============================================================================
// Time zone + MVC/Razor
// ============================================================================
builder.Services.AddSingleton<IAppTimeZoneService, AppTimeZoneService>();

builder.Services.AddSingleton(sp => new OperatorAuditTrail(
    Path.Combine(dataPath, "bareprox_audit.db"), sp.GetRequiredService<ILogger<OperatorAuditTrail>>()));
builder.Services.AddHostedService(sp => new OperatorAuditArchiveWorker(
    sp.GetRequiredService<OperatorAuditTrail>(),
    sp.GetRequiredService<ILogger<OperatorAuditArchiveWorker>>(),
    Path.Combine(logFolder, "audit")));
if (isConfigured)
{
    // This handler constructs UserManager/RoleManager, which are registered
    // only after database configuration. Keep first-run setup DI-valid.
    builder.Services.AddScoped<IAuthorizationHandler, BareProxPermissionHandler>();
}
builder.Services.AddControllersWithViews(options =>
{
    // Until database setup is completed, only /Setup/Config is routable
    // (see the startup request gate below). Configured installs retain
    // the normal fail-closed RBAC convention on all application actions.
    if (isConfigured)
    {
        options.Conventions.Add(new BareProxPermissionConvention());
        options.Filters.Add<BareProx.Services.Features.MigrationFeatureRequestFilter>();
    }
});
builder.Services.AddRazorPages();

// ============================================================================
// Proxmox backup settings
// ============================================================================

builder.Services.AddOptions<BackupThrottlesOptions>()
    .Bind(builder.Configuration.GetSection("BackupThrottles"))
    .Validate(o =>
        o.MaxParallelVmStatus > 0 &&
        o.MaxParallelProxmoxSnapshotCreates > 0 &&
        o.MaxParallelProxmoxSnapshotDeletes > 0 &&
        o.MaxParallelPerNodeSnapshotCreate > 0 &&
        o.MaxParallelPerNodeSnapshotDelete > 0 &&
        o.ProxmoxSnapshotWaitTimeoutMinutes > 0 &&
        o.CleanupBudgetMinutes > 0 &&
        o.OntapCloneWaitTimeoutMinutes > 0 && o.OntapCloneWaitTimeoutMinutes <= 71582,
        "BackupThrottles values must satisfy their configured minimums; OntapCloneWaitTimeoutMinutes must be between 1 and 71582.")
    .ValidateOnStart();


// ============================================================================
// Authentication and permission policies — identical in DEBUG and Release
// ============================================================================
builder.Services.AddAuthorization(options =>
{
    // The first-run setup host has NO Identity scheme or database yet.
    // An authenticated fallback here would attempt ChallengeAsync with no
    // DefaultChallengeScheme, crashing even the initial setup experience.
    // Do not relax the configured host's authentication or RBAC policies.
    if (isConfigured)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();

        // A signed-in user alone is insufficient for application actions.
        foreach (var permission in BareProxPermissions.All)
            options.AddPolicy(permission, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new BareProxPermissionRequirement(permission)));
    }
});

// Serilog applies the application and framework capture levels in both Debug and Release.
builder.Logging.SetMinimumLevel(LogLevel.Trace);

// ============================================================================
//
// Kestrel HTTPS (self-signed via CertificateService)
//
// ============================================================================
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(80);

    options.ListenAnyIP(443, listenOpts =>
    {
        listenOpts.UseHttps(httpsOpts =>
        {
            var sp = options.ApplicationServices;
            var certService = sp.GetRequiredService<CertificateService>();
            var cert = certService.CurrentCertificate
                      ?? throw new InvalidOperationException("Failed to load or generate the self-signed certificate.");
            httpsOpts.ServerCertificate = cert;
        });
    });
});

var app = builder.Build();

// Local recovery never starts Kestrel, hosted workers, startup migrations or queues.
if (localAccountRecovery)
{
    Environment.ExitCode = await LocalAccountRecovery.RunAsync(app.Services, isConfigured, args);
    return;
}

// Keep process lifecycle markers visible even when application verbosity is raised.
var lifecycleLog = Log.ForContext("SourceContext", SystemLogSettings.LifecycleSource);
var processId = Environment.ProcessId;
app.Lifetime.ApplicationStarted.Register(() =>
    lifecycleLog.Information("System start: BareProx started (process {ProcessId}).", processId));
app.Lifetime.ApplicationStopping.Register(() =>
    lifecycleLog.Information("System stop: BareProx shutdown requested (process {ProcessId}).", processId));
app.Lifetime.ApplicationStopped.Register(() =>
    lifecycleLog.Information("System stopped: BareProx shutdown completed (process {ProcessId}).", processId));

// ============================================================================
// Ensure Databases & Migrate
// ============================================================================
if (isConfigured)
{
    // SQLite journaling is persistent database metadata. Configure it once per
    // database at startup, not from every EF connection-open interceptor.
    // A transient SQLITE_BUSY/LOCKED is retried only during startup setup.
    static void WithSqliteStartupRetry(Action work, Microsoft.Extensions.Logging.ILogger logger, string database)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { work(); return; }
            catch (SqliteException ex) when ((ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6) && attempt < 3)
            {
                logger.LogWarning("SQLite database {Database} busy during startup (attempt {Attempt}/3). Retrying.", database, attempt);
                Thread.Sleep(TimeSpan.FromSeconds(2 * attempt));
            }
        }
    }

    static void ConfigureSqliteWal(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 30000; PRAGMA journal_mode = WAL;";
        command.ExecuteNonQuery();
    }

    using var scope = app.Services.CreateScope();
    var cfg = scope.ServiceProvider.GetRequiredService<IOptions<DbConfigModel>>().Value;
    var encSvc = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    // --- Main DB (ApplicationDbContext)
    var mainDatabaseReady = false;
    try
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (!string.Equals(cfg.DbType, "Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var masterCsb = new SqlConnectionStringBuilder
            {
                DataSource = cfg.DbServer,
                InitialCatalog = "master",
                UserID = cfg.DbUser,
                Password = encSvc.Decrypt(cfg.DbPassword),
                TrustServerCertificate = true
            };

            using var masterConn = new SqlConnection(masterCsb.ConnectionString);
            masterConn.Open();

            var safeName = cfg.DbName.Replace("]", "]]");
            var sql = $@"
                IF DB_ID(N'{safeName}') IS NULL
                    CREATE DATABASE [{safeName}];
            ";
            using var cmd = new SqlCommand(sql, masterConn);
            cmd.ExecuteNonQuery();

            logger.LogInformation("Database '{DbName}' verified/created.", cfg.DbName);
        }
        else
        {
            var dbPath = Path.Combine(dataPath, $"{cfg.DbName}.db");
            WithSqliteStartupRetry(() => ConfigureSqliteWal(dbPath), logger, cfg.DbName);
        }

        if (string.Equals(cfg.DbType, "Sqlite", StringComparison.OrdinalIgnoreCase))
            WithSqliteStartupRetry(() => dbContext.Database.Migrate(), logger, cfg.DbName);
        else
            dbContext.Database.Migrate();
        mainDatabaseReady = true;
        logger.LogInformation("Migrations applied to '{DbName}'.", cfg.DbName);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Migration phase failed for '{DbName}'.", cfg.DbName);
    }

    // Reconcile prior-process backup/restore jobs before hosted workers start.
    // Do not change any existing per-VM evidence or replay infrastructure actions.
    if (mainDatabaseReady)
    {
        try
        {
            await using var recoveryDb = scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext();
            const string status = "Interrupted (BareProx restarted)";
            string[] terminalStatuses =
            {
                "Completed", "Completed with warnings", "Failed", "Error",
                "Aborted", "Cancelled", "Canceled", status
            };
            // Backup has many intermediate progress labels. Completion time and
            // terminal status, not a list of known active phases, define this sweep.
            var interrupted = await recoveryDb.Jobs
                .Where(j => (j.Type == "Restore" || j.Type == "Backup") &&
                    j.CompletedAt == null &&
                    (j.Status == null || !terminalStatuses.Contains(j.Status)))
                .OrderBy(j => j.Id).ToListAsync();
            var now = DateTime.UtcNow;
            foreach (var job in interrupted)
            {
                var previousStatus = string.IsNullOrWhiteSpace(job.Status) ? "Unknown" : job.Status;
                var message = job.Type == "Backup"
                    ? $"BareProx restarted during '{previousStatus}'. Check for paused VMs and leftover Proxmox or NetApp snapshots."
                    : status;
                job.Status = status;
                job.CompletedAt = now;
                var result = await recoveryDb.JobVmResults
                    .Where(r => r.JobId == job.Id).OrderBy(r => r.Id).FirstOrDefaultAsync();
                if (result == null)
                {
                    // A queued job may never have created a VM row. Add only a
                    // job-level log carrier, not a fabricated VM outcome.
                    result = new JobVmResult
                    {
                        JobId = job.Id, VMID = 0, VmName = job.RelatedVm ?? "",
                        Status = status, StartedAtUtc = job.StartedAt, CompletedAtUtc = now
                    };
                    recoveryDb.JobVmResults.Add(result);
                }
                recoveryDb.JobVmLogs.Add(new JobVmLog
                {
                    JobVmResult = result, Level = "Warning", Message = message, TimestampUtc = now
                });
            }
            await recoveryDb.SaveChangesAsync();
            logger.LogInformation("Marked {Count} prior-process backup/restore jobs interrupted.", interrupted.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to reconcile interrupted backup/restore jobs at startup.");
        }
    }

    // --- Migration-only storage ownership and interrupted run recovery.
    // Single-instance startup occurs before any hosted migration worker starts.
    // MainDB schema migrations above must succeed before reading legacy rows.
    // The dedicated SQLite cutover is automatic, with no staging toggle.
    if (string.Equals(cfg.DbType, "Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        var routing = scope.ServiceProvider.GetRequiredService<MigrationStoreRoutingState>();
        if (!mainDatabaseReady)
        {
            routing.FailClosed("the MainDB schema upgrade");
            logger.LogError(
                "Migration blocked: main database schema upgrade did not complete. " +
                "Backup/restore database services retain their existing initialization behavior.");
        }
        else
        {
            try
            {
                var coordinator = scope.ServiceProvider
                    .GetRequiredService<MigrationDatabaseCutoverCoordinator>();
                var originalDatabasePath = Path.Combine(dataPath, $"{cfg.DbName}.db");
                var cutover = coordinator.InitializeAsync(originalDatabasePath, logger)
                    .GetAwaiter().GetResult();
                logger.LogInformation(
                    "Migration SQLite ownership: {Description}", cutover.Description);

                // Once the dedicated store is durably owned and validated,
                // retire all six legacy migration tables, including copied
                // historical rows. Nothing in backup/restore is retired.
                // The historical EF migration classes/history must remain
                // available for upgrades from public master.
                try
                {
                    var dedicatedDatabasePath = Path.Combine(dataPath, "bareprox_migration.db");
                    var retired = MigrationLegacyTableRetirement.RetireTransferredTablesAsync(
                        originalDatabasePath, dedicatedDatabasePath).GetAwaiter().GetResult();
                    if (retired > 0)
                        logger.LogInformation(
                            "Retired {Count} transferred legacy migration tables from MainDB after verified dedicated ownership.",
                            retired);
                }
                catch (Exception retirementError)
                {
                    // Legacy retirement is optional and must never
                    // interfere with the already-completed migration cutover.
                    // No table removal is attempted when verification fails.
                    logger.LogWarning(retirementError,
                        "Legacy migration-table retirement was skipped; dedicated ownership remains unchanged.");
                }
            }
            catch (Exception ex)
            {
                // Never run migration against an ambiguous main/dedicated owner.
                // Backup, restore and shared infrastructure keep ApplicationDbContext.
                routing.FailClosed("dedicated SQLite schema, data transfer, ownership or recovery verification");
                logger.LogError(ex,
                    "Migration SQLite cutover/verification failed; all migration reads and " +
                    "writes are blocked until startup ownership can be safely reconciled. " +
                    "No legacy records were deleted.");
            }
        }
    }
    else if (mainDatabaseReady)
    {
        // Existing SQL Server installations continue to use their original
        // ApplicationDbContext for migration until a separately designed
        // non-SQLite migration store is supported.
        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var interruptedCount = MigrationStartupRecoveryService
                .MarkInterruptedAsync(dbContext, logger).GetAwaiter().GetResult();
            MigrationStartupRecoveryService
                .ReleaseCompletedLegacyLeaseAsync(dbContext, logger, interruptedCount)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Unable to reconcile interrupted SQL Server migration statuses at startup.");
        }
    }

    // --- Query DB (QueryDbContext -> bareprox_query.db)
    try
    {
        var queryDbPath = Path.Combine(dataPath, "bareprox_query.db");
        WithSqliteStartupRetry(() => ConfigureSqliteWal(queryDbPath), logger, "bareprox_query");

        var queryCtx = scope.ServiceProvider.GetRequiredService<QueryDbContext>();
        WithSqliteStartupRetry(() => queryCtx.Database.Migrate(), logger, "bareprox_query");
        logger.LogInformation("Migrations applied to query database '{File}'.", queryDbPath);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Migration phase failed for QueryDbContext (bareprox_query.db).");
    }

    // --- Role and permission initialization after MainDB migration.
    // Existing accounts are preserved. A fresh installation creates the
    // first Administrator through /Setup/Admin, never through a hard-coded
    // password. Restrict initial access to trusted networks until setup.
    if (mainDatabaseReady)
    {
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        await BareProxRoleSeeder.SeedAsync(users, roles, logger);
    }
    else
    {
        throw new InvalidOperationException(
            "BareProx RBAC initialization requires an accessible migrated MainDB. Startup aborted.");
    }
}

// ============================================================================
// Redirect if not configured
// ============================================================================
if (!isConfigured)
{
    app.MapGet("/", ctx =>
    {
        ctx.Response.Redirect("/Setup/Config");
        return Task.CompletedTask;
    }).AllowAnonymous();
}

// ============================================================================
// Middleware pipeline
// ============================================================================
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    // /Home/Error is not an MVC action. Render an independent HTTP 500 handler
    // so an exception does not turn into a misleading secondary 404.
    // Do not resolve Identity, databases or migration services during errors.
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(
            "BareProx encountered an unexpected error. Check the server logs. Request ID: " +
            context.TraceIdentifier);
    }));
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.Use(HttpApiLog.ObserveIncomingAsync);

// Before a database has been configured, Identity authentication and its
// challenge scheme do not exist. Prevent EVERY non-setup dynamic endpoint
// from reaching MVC/authorization (including /Home/Error and Identity UI).
// Static assets are already served above. Only first-run setup actions may run;
// saving its configuration still requires an application restart.
if (!isConfigured)
{
    app.Use(async (context, next) =>
    {
        var path = (context.Request.Path.Value ?? "").TrimEnd('/');
        var setupConfig = string.Equals(path, "/Setup/Config",
            StringComparison.OrdinalIgnoreCase);
        var setupRestartPage = string.Equals(path, "/Setup/Restart",
            StringComparison.OrdinalIgnoreCase);
        var setupRestartPost = string.Equals(path, "/Setup/RestartNow",
            StringComparison.OrdinalIgnoreCase);
        // RestartNow is still protected by ASP.NET antiforgery and its own
        // persisted-configuration/no-Identity guard inside SetupController.
        if ((setupConfig &&
             (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsPost(context.Request.Method))) ||
            (setupRestartPage && HttpMethods.IsGet(context.Request.Method)) ||
            (setupRestartPost && HttpMethods.IsPost(context.Request.Method)))
        {
            await next(context);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) ||
            HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.Redirect("/Setup/Config");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsync(
            "BareProx setup is not complete. Only the database setup and first-run restart steps are available.");
    });
}

// User creation is administrator-only (Settings -> Users). The built-in
// Identity registration endpoints must not bypass the RBAC user workflow.
// Also disable Identity's built-in self-deletion route: it would bypass
// the last-Administrator safeguards enforced by UsersController.
// Second-factor challenges are handled inside the BareProx sign-in page.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;
    if (path.StartsWith("/Identity/Account/Register", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/Identity/Account/ExternalLogin", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/Identity/Account/LoginWith2fa", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/Identity/Account/LoginWithRecoveryCode", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/Identity/Account/Manage/DeletePersonalData", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

if (isConfigured)
{
    app.UseAuthentication();
    app.Use(app.Services.GetRequiredService<OperatorAuditTrail>().ObserveAsync);
    app.Use(TwoFactorEnrollment.EnforceAsync);
}

// Install authorization explicitly on BOTH paths so WebApplication does
// not automatically insert it ahead of the unconfigured setup gate.
// In first-run mode the only reachable MVC action is [AllowAnonymous].
app.UseAuthorization();

if (isConfigured)
{
    app.Use(async (context, next) =>
    {
        // Initial Administrator setup is the sole anonymous Setup route
        // after database initialization; its action verifies an empty user
        // database; initial enrollment must occur on a trusted network.
        if (context.Request.Path.StartsWithSegments("/Setup") &&
            !context.Request.Path.Equals("/Setup/Admin", StringComparison.OrdinalIgnoreCase) &&
            context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next(context);
    });
}

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapRazorPages();

app.Run();
