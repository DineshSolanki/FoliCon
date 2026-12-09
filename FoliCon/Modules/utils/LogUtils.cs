#nullable enable annotations
using NLog.Targets;
using Sentry;
using Sentry.NLog;

namespace FoliCon.Modules.utils;

public static class LogUtils
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly Lock SentrySync = new();
    private static IDisposable? _sentrySdkHandle;

    internal static bool IsSentryInitialized
    {
        get
        {
            lock (SentrySync)
            {
                return _sentrySdkHandle != null;
            }
        }
    }

    public static LoggingConfiguration GetNLogConfig()
    {
        Logger.Info("Getting NLog Configuration");
        LoadConfigurationFromNLog();

        var config = new LoggingConfiguration();
        var logPath = GetLogPath();
        var fileLogLevel = GetFileLogLevel();
  
        var fileTarget = ConfigureFileTarget(logPath);
        var consoleTarget = ConfigureConsoleTarget();

        config.AddRule(fileLogLevel, LogLevel.Fatal, fileTarget);
        config.AddRule(LogLevel.Debug, LogLevel.Fatal, consoleTarget);
    
        Logger.Info("NLog configuration loaded");
        return config;
    }

    private static void LoadConfigurationFromNLog() => LogManager.Setup().LoadConfigurationFromFile();

    private static string GetLogPath() => LogManager.Configuration?.Variables["logDirectory"].Render(LogEventInfo.CreateNullEvent());

    private static LogLevel GetFileLogLevel() => LogLevel.FromString(LogManager.Configuration?.Variables["fileLogLevel"].Render(LogEventInfo.CreateNullEvent()) ?? "Error");

    private static FileTarget ConfigureFileTarget(string logPath)
    {
        return new FileTarget
        {
            Name = "fileTarget",
            FileName = logPath,
            Layout = logLayoutString
        };
    }

    private static ColoredConsoleTarget ConfigureConsoleTarget()
    {
        return new ColoredConsoleTarget
        {
            Name = "consoleTarget",
            UseDefaultRowHighlightingRules = true,
            EnableAnsiOutput = true,
            Layout = logLayoutString
        };
    }

    private const string logLayoutString = "[${date:format=yyyy-MM-dd HH\\:mm\\:ss.ffff}]-[v${assembly-version:format=Major.Minor.Build}]-${callsite}:${callsite-linenumber}-|${uppercase:${level}}: ${message} ${exception:format=tostring}";

    // Compute the app release version for Sentry. Prefer AssemblyVersion to avoid stale InformationalVersion (<Version> in csproj).
    private static string GetAppRelease()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var ver = asm?.GetName().Version;
            if (ver != null)
            {
                // Trim a trailing .0 revision for cleaner display
                return ver.Revision == 0 ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : ver.ToString();
            }

            // Fallback to file version if available
            var fileVer = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            if (!string.IsNullOrWhiteSpace(fileVer))
            {
                return fileVer!;
            }
        }
        catch
        {
            // ignore and fall through to default
        }
        return "unknown";
    }

    internal static void InitializeSentry()
    {
        lock (SentrySync)
        {
            if (_sentrySdkHandle != null)
            {
                return;
            }

            var release = GetAppRelease();
            Logger.Debug($"Configuring Sentry with release: {release}");
            _sentrySdkHandle = SentrySdk.Init(options =>
            {
                options.Dsn = Environment.GetEnvironmentVariable("SENTRY_DSN") ?? string.Empty;
                options.Environment = "Development";
                options.Release = release;
                options.SendDefaultPii = true;
                options.ShutdownTimeout = TimeSpan.FromSeconds(5);
                options.FlushTimeout = TimeSpan.FromSeconds(5);
                options.Debug = false;
                options.IsGlobalModeEnabled = true;
                options.AutoSessionTracking = true;
                options.AddExceptionFilterForType<UnauthorizedAccessException>();
            });

            SentrySdk.ConfigureScope(scope =>
            {
                scope.User = new SentryUser { Username = Environment.MachineName };
            });
        }
    }

    internal static void ShutdownSentry()
    {
        lock (SentrySync)
        {
            _sentrySdkHandle?.Dispose();
            _sentrySdkHandle = null;
        }
    }

    internal static SentryTarget GetSentryTarget()
    {
        var sentryTarget = new SentryTarget
        {
            Name = "sentry",
            Layout = "${message} ${exception:format=tostring}",
            BreadcrumbLayout = "${message}",
            MinimumBreadcrumbLevel = LogLevel.Debug.ToString()!,
            MinimumEventLevel = LogLevel.Error.ToString()!,
            MinimumLogLevel = LogLevel.Off.ToString()!,
            IncludeEventDataOnBreadcrumbs = true
        };
        sentryTarget.Options.User = new SentryNLogUser { Username = Environment.MachineName };
        sentryTarget.Tags.Add(new TargetPropertyWithContext("exception", "${exception:format=shorttype}"));
        return sentryTarget;
    }
}