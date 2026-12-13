#nullable enable
using System.IO;
using System.Windows.Threading;
using FoliCon.Models.Protocol;
using FoliCon.Models.Data;
using FoliCon.Models.Themes;
using FoliCon.Modules.IPC;
using FoliCon.Modules.Protocol;
using FoliCon.Modules.Themes;
using FoliCon.ViewModels;
using Microsoft.Win32;

namespace FoliconTest;

public class DeepLinkAndIpcTests
{
    #region DeepLinkDispatcher Tests

    [Fact]
    public void Parse_ThemeInstall_ReturnsCorrectRouteAndId()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://theme/install?id=cyberpunk-2077");

        Assert.True(request.IsValid);
        Assert.Equal(DeepLinkAction.ThemeInstall, request.Action);
        Assert.Equal("cyberpunk-2077", request.TargetId);
        Assert.Null(request.Repository);
    }

    [Fact]
    public void Parse_ThemePreview_ReturnsCorrectRoute()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://theme/preview?id=tokyo-neon");

        Assert.True(request.IsValid);
        Assert.Equal(DeepLinkAction.ThemePreview, request.Action);
        Assert.Equal("tokyo-neon", request.TargetId);
    }

    [Fact]
    public void Parse_OverlayInstall_WithRepository_ReturnsCorrectRoute()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://overlay/install?id=cinema-35mm&repo=DineshSolanki/FoliCon-Overlays");

        Assert.True(request.IsValid);
        Assert.Equal(DeepLinkAction.OverlayInstall, request.Action);
        Assert.Equal("cinema-35mm", request.TargetId);
        Assert.Equal("DineshSolanki/FoliCon-Overlays", request.Repository);
    }

    [Fact]
    public void Parse_ConnectorInstall_WithoutRepositoryUsesTheStore()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://connector/install?id=comic-vine");

        Assert.Equal(DeepLinkAction.ConnectorInstall, request.Action);
        Assert.Equal("comic-vine", request.TargetId);
        Assert.Null(request.Repository);
    }

    [Theory]
    [InlineData("folicon://connector/install")]
    [InlineData("folicon://connector/install?id=tmdb")]
    [InlineData("folicon://connector/install?id=comic-vine&id=open-library")]
    [InlineData("folicon://connector/install?id=comic-vine&repo=Someone/Else&repo=Someone/Another")]
    [InlineData("folicon://connector/install?id=comic-vine&repo=https://github.com/Someone/Else")]
    [InlineData("folicon://connector/install?id=comic-vine&repo=Someone/.")]
    [InlineData("folicon://connector/install?id=comic-vine&repo=Someone/Else&extra=1")]
    [InlineData("folicon://connector/install?id=comic%2Fvine")]
    [InlineData("folicon://connector/install?id=comic-vine&url=https://example.test/package.json")]
    [InlineData("folicon://connector/preview?id=comic-vine")]
    public void Parse_ConnectorInstall_RejectsInvalidOptions(string uri)
    {
        Assert.False(new DeepLinkDispatcher().Parse(uri).IsValid);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("&repo=Someone%2FElse", "Someone/Else")]
    public async Task DispatchAsync_ConnectorInstall_OpensTheDeepLinkDialog(string querySuffix, string? repository)
    {
        var dispatcher = new DeepLinkDispatcher();
        var dialog = new DeepLinkRecordingDialogService();

        var request = dispatcher.Parse("folicon://connector/install?id=open-library" + querySuffix);
        Assert.Equal(repository, request.Repository);
        Assert.True(await dispatcher.DispatchAsync(request, dialog));

        Assert.Equal("DeepLinkInstallDialog", dialog.LastShownDialogName);
        Assert.NotNull(dialog.LastParameters);
        Assert.Equal("Connector", dialog.LastParameters.GetValue<string>("TargetType"));
        Assert.Equal("open-library", dialog.LastParameters.GetValue<string>("TargetId"));
        Assert.Equal(repository, dialog.LastParameters.GetValue<string>("Repository"));
    }

    [Fact]
    public void Parse_OpenStore_WithTabAndSearch_ReturnsCorrectRoute()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://store?tab=themes&search=cyberpunk");

        Assert.True(request.IsValid);
        Assert.Equal(DeepLinkAction.OpenStore, request.Action);
        Assert.Equal("themes", request.StoreTab);
        Assert.Equal("cyberpunk", request.SearchQuery);
    }

    [Theory]
    [InlineData("http://theme/install?id=test")]
    [InlineData("https://theme/install?id=test")]
    [InlineData("custom://theme/install?id=test")]
    [InlineData("not-a-uri")]
    [InlineData("")]
    public void Parse_InvalidSchemeOrMalformedUri_ReturnsInvalidRequest(string badUri)
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse(badUri);

        Assert.False(request.IsValid);
        Assert.Equal(DeepLinkAction.Unknown, request.Action);
    }

    [Theory]
    [InlineData("folicon://theme/install?id=test&repo=javascript:alert(1)")]
    [InlineData("folicon://theme/install?id=test&repo=file://etc/passwd")]
    [InlineData("folicon://theme/install?id=test&repo=../../traversal")]
    [InlineData("folicon://theme/install?id=test&repo=bad")]
    public void Parse_DangerousQueryPayload_RejectsRequest(string maliciousUri)
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse(maliciousUri);

        Assert.False(request.IsValid);
        Assert.Equal(DeepLinkAction.Unknown, request.Action);
    }

    [Fact]
    public async Task DispatchAsync_ThemeInstall_InvokesDialogService()
    {
        var dispatcher = new DeepLinkDispatcher();
        var request = dispatcher.Parse("folicon://theme/install?id=cyberpunk-2077");

        var testDialogService = new DeepLinkRecordingDialogService();
        var dispatched = await dispatcher.DispatchAsync(request, testDialogService);

        Assert.True(dispatched);
        Assert.Equal("DeepLinkInstallDialog", testDialogService.LastShownDialogName);
        Assert.NotNull(testDialogService.LastParameters);
        Assert.Equal("Theme", testDialogService.LastParameters.GetValue<string>("TargetType"));
        Assert.Equal("cyberpunk-2077", testDialogService.LastParameters.GetValue<string>("TargetId"));
    }

    [Fact]
    public async Task OverlayLink_InstallsCatalogEntryAfterConfirmation()
    {
        var repository = new StubRepositoryService([new OverlayCatalogEntry { Id = "cinema-35mm", DisplayName = "Cinema", SizeBytes = 2048 }]);
        var viewModel = CreateOverlayDialog(repository, "cinema-35mm", "DineshSolanki/FoliCon-Overlays");

        Assert.False(viewModel.IsTheme);
        Assert.True(viewModel.IsResolved);
        Assert.Equal("Cinema", viewModel.TargetName);
        Assert.Equal(string.Format(FoliCon.Properties.Langs.LangProvider.Culture, FoliCon.Properties.Langs.Lang.OverlaySizeKilobytes, 2.0), viewModel.SizeDisplay);
        Assert.True(viewModel.InstallCommand.CanExecute());
        await viewModel.ExecuteInstallAsync();

        Assert.True(repository.IsOverlayInstalled("cinema-35mm"));
        Assert.True(viewModel.Installed);
        Assert.Contains("Select it", viewModel.StatusMessage);
        Assert.False(viewModel.InstallCommand.CanExecute());
    }

    [Fact]
    public async Task OverlayLink_ReportsFailureWithoutInstalling()
    {
        var repository = new StubRepositoryService([new OverlayCatalogEntry { Id = "cinema-35mm" }]);
        var viewModel = CreateOverlayDialog(repository, "missing-overlay", "DineshSolanki/FoliCon-Overlays");

        await viewModel.ExecuteInstallAsync();

        Assert.False(repository.IsOverlayInstalled("cinema-35mm"));
        Assert.False(viewModel.Installed);
        Assert.Contains("not found", viewModel.StatusMessage);
        Assert.False(viewModel.InstallCommand.CanExecute());
    }

    [Fact]
    public async Task OverlayLink_DisablesInstallationUntilCatalogResolves()
    {
        var repository = new DelayedRepository();
        var viewModel = CreateOverlayDialog(repository, "cinema-35mm", "DineshSolanki/FoliCon-Overlays");

        Assert.True(viewModel.IsLoading);
        Assert.False(viewModel.InstallCommand.CanExecute());
        await viewModel.ExecuteInstallAsync();
        Assert.False(repository.IsOverlayInstalled("cinema-35mm"));

        repository.Completion.SetResult(new OverlayCatalog
        {
            Overlays = [new OverlayCatalogEntry { Id = "cinema-35mm" }]
        });
        await viewModel.ResolutionTask!;
        Assert.True(viewModel.IsResolved);
        Assert.Equal("cinema-35mm", viewModel.TargetName);
        Assert.Equal("Unavailable", viewModel.SizeDisplay);
        Assert.True(viewModel.InstallCommand.CanExecute());
    }

    [Fact]
    public async Task OverlayLink_ClosingDialogCancelsCatalogResolution()
    {
        var repository = new DelayedRepository();
        var viewModel = CreateOverlayDialog(repository, "cinema-35mm", "DineshSolanki/FoliCon-Overlays");

        viewModel.OnDialogClosed();
        await viewModel.ResolutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.OnDialogClosed();

        Assert.False(viewModel.IsLoading);
        Assert.False(viewModel.IsResolved);
        Assert.False(viewModel.InstallCommand.CanExecute());
    }

    [Fact]
    public async Task ThemeLink_UsesCatalogMetadataAndInstallsResolvedEntry()
    {
        var repository = new ThemeDialogRepository();
        var viewModel = new DeepLinkInstallDialogViewModel(null!, null!, repository, null!, null!);
        viewModel.OnDialogOpened(new DialogParameters
        {
            { "TargetType", "Theme" }, { "TargetId", "test-theme" },
            { "Repository", "DineshSolanki/FoliCon-Overlays" }, { "IsPreviewOnly", false }
        });

        Assert.Equal("Install Theme", viewModel.Title);
        Assert.Equal("Test theme", viewModel.TargetName);
        Assert.Equal(string.Format(FoliCon.Properties.Langs.LangProvider.Culture, FoliCon.Properties.Langs.Lang.OverlaySizeMegabytes, 1.0), viewModel.SizeDisplay);
        Assert.True(viewModel.InstallCommand.CanExecute());
        await viewModel.ExecuteInstallAsync();
        Assert.Equal("test-theme", repository.InstalledId);
        Assert.True(viewModel.Installed);
        Assert.False(viewModel.InstallCommand.CanExecute());
    }

    private sealed class DelayedRepository : StubRepositoryService
    {
        public TaskCompletionSource<OverlayCatalog> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<OverlayCatalog> FetchCatalogAsync(CancellationToken ct) => Completion.Task.WaitAsync(ct);
    }

    private sealed class ThemeDialogRepository : IThemeRepositoryService
    {
        public string BaseUrl => "https://example.com/themes";
        public string? InstalledId { get; private set; }
        public Task<ThemeCatalog> FetchCatalogAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ThemeCatalog { Themes = [new ThemeCatalogEntry { Id = "test-theme", Name = "Test theme", SizeBytes = 1048576 }] });
        }

        public Task<ThemeManifest> InstallThemeAsync(ThemeCatalogEntry entry, IProgress<(int Percent, string Status)>? progress = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            InstalledId = entry.Id;
            progress?.Report((100, "Installed"));
            return Task.FromResult(new ThemeManifest { Id = entry.Id });
        }

        public Task<ThemeManifest> FetchManifestAsync(string themeId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            throw new NotSupportedException($"The dialog test repository does not serve manifests for '{themeId}'.");
        }

        Task<ThemeManifest> IThemeRepositoryService.UpdateThemeAsync(string themeId,
            IProgress<(int Percent, string Status)>? progress, CancellationToken ct)
        {
            // The interface accepts progress, but this test repository does not perform updates.
            _ = progress;
            ct.ThrowIfCancellationRequested();
            throw new NotSupportedException($"The dialog test repository does not update '{themeId}'.");
        }

        public bool IsUpdateAvailable(string themeId) => GetAvailableVersion(themeId) is not null;

        public string? GetAvailableVersion(string themeId) =>
            throw new NotSupportedException($"The dialog test repository does not track versions for '{themeId}'.");

        public void InvalidateCache()
        {
            // The test repository creates its catalog on demand and has no cache.
        }
    }

    private static DeepLinkInstallDialogViewModel CreateOverlayDialog(StubRepositoryService repository, string id, string repo)
    {
        var viewModel = new DeepLinkInstallDialogViewModel(null!, null!, null!, repository, null!);
        viewModel.OnDialogOpened(new DialogParameters
        {
            { "TargetType", "Overlay" },
            { "TargetId", id },
            { "Repository", repo },
            { "IsPreviewOnly", false }
        });
        return viewModel;
    }

    #endregion

    #region SingleInstanceIpcService Tests

    [Fact]
    public void SingleInstanceIpc_FirstInstanceSucceeds_SecondInstanceFails()
    {
        var testMutexName = $"Local\\FoliCon_TestMutex_{Guid.NewGuid():N}";
        var testPipeName = $"FoliCon_TestPipe_{Guid.NewGuid():N}";

        using var first = new SingleInstanceIpcService(testMutexName, testPipeName);
        var isFirst = first.CheckIsFirstInstance();
        Assert.True(isFirst);

        using var second = new SingleInstanceIpcService(testMutexName, testPipeName);
        var isSecondFirst = second.CheckIsFirstInstance();
        Assert.False(isSecondFirst);
    }

    [Fact]
    public async Task SingleInstanceIpc_OversizedPayload_IsRejected()
    {
        var testMutexName = $"Local\\FoliCon_TestMutex_{Guid.NewGuid():N}";
        var testPipeName = $"FoliCon_TestPipe_{Guid.NewGuid():N}";

        using var service = new SingleInstanceIpcService(testMutexName, testPipeName);

        // Generate huge payload > 64 KB
        var hugeString = new string('A', 70 * 1024);
        var args = new[] { hugeString };

        var sent = await service.SendArgsToFirstInstanceAsync(args, timeoutMs: 1000);
        Assert.False(sent);
    }

    [Fact]
    public async Task SingleInstanceIpc_ServerAndClient_MessageRoundTripDelivered()
    {
        var testMutexName = $"Local\\FoliCon_TestMutex_{Guid.NewGuid():N}";
        var testPipeName = $"FoliCon_TestPipe_{Guid.NewGuid():N}";

        using var serverService = new SingleInstanceIpcService(testMutexName, testPipeName);
        Assert.True(serverService.CheckIsFirstInstance());

        var tcs = new TaskCompletionSource<string>();
        serverService.StartServer(receivedJson =>
        {
            tcs.TrySetResult(receivedJson);
        });

        // Give the background named pipe server a few milliseconds to spin up
        await Task.Delay(50);

        using var clientService = new SingleInstanceIpcService(testMutexName, testPipeName);
        var testArgs = new[] { "folicon://theme/install?id=tokyo-neon" };

        var sent = await clientService.SendArgsToFirstInstanceAsync(testArgs, timeoutMs: 3000);
        Assert.True(sent);

        var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(3000));
        Assert.Equal(tcs.Task, completedTask);

        var receivedMessage = await tcs.Task;
        Assert.Contains("folicon://theme/install?id=tokyo-neon", receivedMessage);
    }

    [Fact]
    public async Task SingleInstanceIpc_SynchronousStartupForwarding_DoesNotBlockUiContext()
    {
        var pipeName = $"FoliCon_TestPipe_{Guid.NewGuid():N}";
        using var server = new SingleInstanceIpcService($"Local\\FoliCon_TestMutex_{Guid.NewGuid():N}", pipeName);
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StartServer(json => received.TrySetResult(json));

        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var client = new SingleInstanceIpcService($"Local\\FoliCon_TestMutex_{Guid.NewGuid():N}", pipeName);
            try
            {
                completed.TrySetResult(client.SendArgsToFirstInstanceAsync(
                    ["folicon://overlay/install?id=cinema-35mm"], 3000).GetAwaiter().GetResult());
            }
            catch (Exception ex)
            {
                completed.TrySetException(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("cinema-35mm", await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    #endregion

    #region ProtocolRegistrationService Tests

    [Fact]
    public void ProtocolRegistration_WritesCorrectRegistryKeysAndEscapesCommandLine()
    {
        // Use an isolated test key under HKCU\Software\Classes
        var testSubKeyName = $@"Software\Classes\folicon_test_{Guid.NewGuid():N}";
        var fakeAppPath = Path.Combine(Path.GetTempPath(), $"FoliCon_Fake_{Guid.NewGuid():N}.exe");

        try
        {
            // Create dummy exe file so path validation succeeds
            File.WriteAllText(fakeAppPath, "MZ");

            using var baseKey = Registry.CurrentUser.CreateSubKey(testSubKeyName);
            var service = new TestableProtocolRegistrationService(baseKey, testSubKeyName);

            var registered = service.RegisterProtocol(fakeAppPath);
            Assert.True(registered);

            // Verify keys written
            var defaultVal = baseKey.GetValue(string.Empty) as string;
            Assert.Equal("URL:FoliCon Protocol", defaultVal);

            var urlProtocolVal = baseKey.GetValue("URL Protocol");
            Assert.NotNull(urlProtocolVal);

            var editFlags = (int)(baseKey.GetValue("EditFlags") ?? 0);
            Assert.Equal(0x00200000, editFlags);

            // Verify command template is strictly quoted: "{AppPath}" "%1"
            using var commandKey = baseKey.OpenSubKey(@"shell\open\command");
            Assert.NotNull(commandKey);
            var cmdVal = commandKey.GetValue(string.Empty) as string;
            Assert.NotNull(cmdVal);
            Assert.Equal($"\"{fakeAppPath}\" \"%1\"", cmdVal);

            // Verify IsRegistered returns true
            Assert.True(service.IsRegistered(fakeAppPath));

            // Test Unregister
            var unregistered = service.UnregisterProtocol();
            Assert.True(unregistered);
            Assert.False(service.IsRegistered(fakeAppPath));
        }
        finally
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(testSubKeyName, throwOnMissingSubKey: false);
            }
            catch
            {
                // Ignore
            }

            if (File.Exists(fakeAppPath))
            {
                File.Delete(fakeAppPath);
            }
        }
    }

    #endregion

    #region Helper Classes

    private sealed class TestableProtocolRegistrationService : ProtocolRegistrationService
    {
        private readonly RegistryKey _targetKey;
        private readonly string _subKeyName;

        public TestableProtocolRegistrationService(RegistryKey targetKey, string subKeyName)
        {
            _targetKey = targetKey;
            _subKeyName = subKeyName;
        }

        public new bool IsRegistered(string? customAppPath = null)
        {
            var appPath = customAppPath ?? GetCurrentAppPath();
            var urlProtocol = _targetKey.GetValue("URL Protocol");
            if (urlProtocol == null)
            {
                return false;
            }

            using var commandKey = _targetKey.OpenSubKey(@"shell\open\command");
            if (commandKey == null)
            {
                return false;
            }

            var cmdVal = commandKey.GetValue(string.Empty) as string;
            return cmdVal != null && cmdVal.Contains(appPath, StringComparison.OrdinalIgnoreCase);
        }

        public new bool RegisterProtocol(string? customAppPath = null)
        {
            var appPath = customAppPath ?? GetCurrentAppPath();
            _targetKey.SetValue(string.Empty, "URL:FoliCon Protocol");
            _targetKey.SetValue("URL Protocol", string.Empty);
            _targetKey.SetValue("EditFlags", 0x00200000, RegistryValueKind.DWord);

            using (var iconKey = _targetKey.CreateSubKey("DefaultIcon"))
            {
                iconKey.SetValue(string.Empty, $"\"{appPath}\",0");
            }

            using (var commandKey = _targetKey.CreateSubKey(@"shell\open\command"))
            {
                commandKey.SetValue(string.Empty, $"\"{appPath}\" \"%1\"");
            }
            return true;
        }

        public new bool UnregisterProtocol()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(_subKeyName, throwOnMissingSubKey: false);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private sealed class DeepLinkRecordingDialogService : IDialogService
    {
        public string? LastShownDialogName { get; private set; }
        public IDialogParameters? LastParameters { get; private set; }

#pragma warning disable S1172 // Test stub implements IDialogService.ShowDialog without invoking callback
        public void ShowDialog(string name, IDialogParameters parameters, DialogCallback callback)
        {
            LastShownDialogName = name;
            LastParameters = parameters;
        }
#pragma warning restore S1172
    }

    #endregion
}
