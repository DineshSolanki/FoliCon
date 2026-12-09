#nullable enable
using FoliCon.Modules.Extension;
using FoliCon.Modules.utils;
using NLog;
using NLog.Config;

namespace FoliconTest;

public class SentryConfigurationTests : IDisposable
{
    private readonly LoggingConfiguration? _originalConfig;
    private readonly string? _originalDsn;

    public SentryConfigurationTests()
    {
        _originalConfig = LogManager.Configuration;
        _originalDsn = Environment.GetEnvironmentVariable("SENTRY_DSN");
        Environment.SetEnvironmentVariable("SENTRY_DSN", null);
        LogUtils.ShutdownSentry();
    }

    public void Dispose()
    {
        LogUtils.ShutdownSentry();
        LogManager.Configuration = _originalConfig;
        Environment.SetEnvironmentVariable("SENTRY_DSN", _originalDsn);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void GetSentryTarget_ConfiguresExpectedTargetSettingsWithoutSdkInitProperties()
    {
        var target = LogUtils.GetSentryTarget();

        Assert.Equal("sentry", target.Name);
        Assert.Equal("${message} ${exception:format=tostring}", target.Layout?.ToString()?.Trim('\''));
        Assert.Equal("${message}", target.BreadcrumbLayout?.ToString()?.Trim('\''));
        Assert.Equal("Debug", target.MinimumBreadcrumbLevel);
        Assert.Equal("Error", target.MinimumEventLevel);
        Assert.Equal("Off", target.MinimumLogLevel);
        Assert.True(target.IncludeEventDataOnBreadcrumbs);
        Assert.Equal(Environment.MachineName, target.Options.User?.Username?.Render(LogEventInfo.CreateNullEvent()));
        Assert.Contains(target.Tags, t => t.Name == "exception");
    }

    [Fact]
    public void SentryConfig_EnableThenDisable_TogglesTargetAndSdkLifecycle()
    {
        var config = new LoggingConfiguration();

        config.SentryConfig(true);

        Assert.True(LogUtils.IsSentryInitialized);
        Assert.False(Sentry.SentrySdk.IsEnabled);
        Assert.Contains(config.AllTargets, t => t.Name.Equals("sentry", StringComparison.OrdinalIgnoreCase));

        config.SentryConfig(false);

        Assert.False(LogUtils.IsSentryInitialized);
        Assert.False(Sentry.SentrySdk.IsEnabled);
        Assert.DoesNotContain(config.AllTargets, t => t.Name.Equals("sentry", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SentryConfig_WithValidDsn_EnablesAndDisablesSentrySdk()
    {
        Environment.SetEnvironmentVariable("SENTRY_DSN", "https://00000000000000000000000000000000@o0.ingest.sentry.io/0");
        var config = new LoggingConfiguration();

        config.SentryConfig(true);

        Assert.True(LogUtils.IsSentryInitialized);
        Assert.True(Sentry.SentrySdk.IsEnabled);
        Assert.Contains(config.AllTargets, t => t.Name.Equals("sentry", StringComparison.OrdinalIgnoreCase));

        config.SentryConfig(false);

        Assert.False(LogUtils.IsSentryInitialized);
        Assert.False(Sentry.SentrySdk.IsEnabled);
        Assert.DoesNotContain(config.AllTargets, t => t.Name.Equals("sentry", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SentryConfig_DisableWhenNeverEnabled_LeavesStateUnchanged()
    {
        var config = new LoggingConfiguration();

        config.SentryConfig(false);

        Assert.False(LogUtils.IsSentryInitialized);
        Assert.Empty(config.AllTargets);
    }
}
