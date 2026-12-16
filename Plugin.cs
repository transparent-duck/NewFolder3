using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DeepDungeon.Fsd.Dalamud;
using DeepDungeon.Fsd.Dalamud.Runtime;
using FFXIVClientStructs.Expansion;
using OmenTools;
using OmenTools.OmenService;

namespace NewFolder3;

public sealed class Plugin : IDalamudPlugin, IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IFramework _framework;
    private readonly Configuration _configuration;
    private readonly WindowSystem _windows = new(ProductIdentity.InternalName);
    private readonly INewFolder3AccessGate _accessGate;
    private readonly FsdApplication _application;
    private readonly YAxisAdjustController _yAxis;
    private readonly FsdWindow _window;
    private bool _disposed;

    public string Name => ProductIdentity.DisplayName;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IPluginLog pluginLog,
        IObjectTable objectTable,
        IPartyList partyList,
        ISigScanner sigScanner,
        ITextureProvider textures)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _commandManager = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));

        FsdApplication? application = null;
        YAxisAdjustController? yAxis = null;
        var omenInitialized = false;
        var nativeInteropInitialized = false;
        var commandRegistered = false;
        var drawSubscribed = false;
        var configSubscribed = false;
        var frameworkSubscribed = false;

        try
        {
            // ItemSourceManager is unrelated to FSD and starts a raw background build that
            // cannot be cancelled during constructor rollback.
            DService.Init(
                pluginInterface,
                static () => new DServiceInitOptions()
                    .Disable<ItemSourceManager>()
                    .Disable<LogMessageManager>()
                    .Disable<TargetManager>()
                    .Disable<UseActionManager>());
            omenInitialized = true;
            nativeInteropInitialized = true;
            ExpansionInterop.Init(sigScanner.SearchBase, out var unresolvedAddresses);
            if (unresolvedAddresses.Count != 0)
                throw new InvalidOperationException($"Unresolved native addresses: {string.Join(", ", unresolvedAddresses)}");

            _configuration =
                pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
            _configuration.Initialize(pluginInterface);
            if (_configuration.Fsd.UseDetailedMap)
            {
                _configuration.Fsd.UseDetailedMap = false;
                _configuration.Save(_configuration.Fsd);
            }
            _accessGate = NewFolder3BuildProfile.CreateAccessGate(pluginInterface, pluginLog);
            string hostVersion = typeof(Plugin).Assembly.GetName().Version?.ToString()
                ?? throw new InvalidOperationException("Standalone host version is unavailable.");

            // FsdApplication injects the shared Dalamud services required by FSD.
            var yAxisController = new YAxisAdjustController(_configuration, objectTable, partyList, pluginLog);
            yAxis = yAxisController;
            _yAxis = yAxisController;
            application = FsdApplication.CreateStandalone(
                pluginInterface,
                _configuration,
                ProductIdentity.HostIdentity,
                hostVersion,
                NewFolder3BuildProfile.CreateDetailedMapHostOptions(new MapNotice(textures).Draw),
                playerYOffsetProvider: () => yAxisController.ActualYOffset,
                tryAuthorizeFsdStart: _accessGate.TryAuthorizeFsdStart,
                fsdStartDenialNoticeProvider: () => _accessGate.FsdStartDenialNotice);
            _application = application;

            _window = new FsdWindow(_application, _yAxis);
            _windows.AddWindow(_window);

            _commandManager.AddHandler(ProductIdentity.Command, new CommandInfo(OnCommand)
            {
                HelpMessage = $"Open {ProductIdentity.DisplayName} Deep Dungeon FSD."
            });
            commandRegistered = true;

            _pluginInterface.UiBuilder.Draw += Draw;
            drawSubscribed = true;
            _pluginInterface.UiBuilder.OpenConfigUi += OpenWindow;
            configSubscribed = true;
            _framework.Update += OnFrameworkUpdate;
            frameworkSubscribed = true;
        }
        catch (Exception startupError)
        {
            var rollbackErrors = new List<Exception>();
            RollBack(() => { if (frameworkSubscribed) _framework.Update -= OnFrameworkUpdate; }, rollbackErrors);
            RollBack(() => { if (configSubscribed) _pluginInterface.UiBuilder.OpenConfigUi -= OpenWindow; }, rollbackErrors);
            RollBack(() => { if (drawSubscribed) _pluginInterface.UiBuilder.Draw -= Draw; }, rollbackErrors);
            RollBack(() => { if (commandRegistered) _commandManager.RemoveHandler(ProductIdentity.Command); }, rollbackErrors);
            RollBack(_windows.RemoveAllWindows, rollbackErrors);
            RollBack(() => yAxis?.Dispose(), rollbackErrors);
            RollBack(() => application?.Dispose(), rollbackErrors);
            RollBack(() => { if (nativeInteropInitialized) ExpansionInterop.Uninit(); }, rollbackErrors);
            RollBack(() => { if (omenInitialized) DService.Uninit(); }, rollbackErrors);

            if (rollbackErrors.Count == 0)
                throw;

            rollbackErrors.Insert(0, startupError);
            throw new AggregateException("Standalone FSD startup and rollback both failed.", rollbackErrors);
        }
    }

    private static void RollBack(Action action, List<Exception> errors)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
    }

    private void Draw()
    {
        _windows.Draw();
        _yAxis.DrawOverlay();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _application.Update(framework);
        _yAxis.Update(_application.CurrentDeepDungeonState);
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (args.Length > 0 && args[0].Equals("fsd", StringComparison.OrdinalIgnoreCase))
            _application.HandleCommand(args[1..]);
        else
            _window.Toggle();
    }
    private void OpenWindow() => _window.IsOpen = true;

    public void Dispose()
    {
        if (_disposed)
            return;
        _framework.Update -= OnFrameworkUpdate;
        _pluginInterface.UiBuilder.OpenConfigUi -= OpenWindow;
        _pluginInterface.UiBuilder.Draw -= Draw;
        _commandManager.RemoveHandler(ProductIdentity.Command);
        _windows.RemoveAllWindows();
        try { _application.Dispose(); }
        finally { _yAxis.Dispose(); }
        ExpansionInterop.Uninit();
        DService.Uninit();
        _disposed = true;
    }
}
