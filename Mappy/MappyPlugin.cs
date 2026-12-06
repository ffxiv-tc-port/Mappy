using System;
using System.Linq;
using Dalamud.Interface.GameFonts;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using KamiLib.Classes;
using KamiLib.CommandManager;
using KamiLib.Window;
using Mappy.Controllers;
using Mappy.Data;
using Mappy.Windows;

namespace Mappy;

public sealed class MappyPlugin : IDalamudPlugin
{
    public MappyPlugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Service>();

        System.LargeAxisFontHandle = Service.PluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle
        {
            SizePt = 72.0f,
            FamilyAndSize = GameFontFamilyAndSize.Axis36,
            Italic = true,
            BaseSkewStrength = 16f,
        });

        System.SystemConfig = SystemConfig.Load();
        System.IconConfig = IconConfig.Load();
        System.FlagConfig = FlagConfig.Load();

        System.Teleporter = new Teleporter(Service.PluginInterface);
        System.LifestreamIpc = new LifestreamIpc();
        System.VnavmeshIpc = new VnavmeshIpc();

        System.CommandManager = new CommandManager(Service.PluginInterface, "mappy");

        System.MapRenderer = new MapRenderer.MapRenderer();

        System.ConfigWindow = new ConfigurationWindow();
        System.MapWindow = new MapWindow();

        System.WindowManager = new WindowManager(Service.PluginInterface);
        System.WindowManager.AddWindow(System.ConfigWindow, WindowFlags.IsConfigWindow | WindowFlags.RequireLoggedIn);
        System.WindowManager.AddWindow(System.MapWindow, WindowFlags.RequireLoggedIn);

        System.FlagController = new FlagController();
        System.AreaMapController = new AddonAreaMapController();
        System.IntegrationsController = new IntegrationsController();
        System.MarkerIpcController = new MarkerIpcController();
        System.RouteOverlayController = new RouteOverlayController();

        Service.PluginInterface.UiBuilder.OpenMainUi += OpenMapWindow;
        Service.Framework.Update += OnFrameworkUpdate;

        System.CommandManager.RegisterCommand(new ToggleCommandHandler
        {
            BaseActivationPath = "/fatelist",
            EnableDelegate = _ => System.WindowManager.OpenOrCreateUnique<FateListWindow>(WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn),
            DisableDelegate = _ => System.WindowManager.GetWindow<FateListWindow>()?.Close(),
            ToggleDelegate = _ => System.WindowManager.GetWindow<FateListWindow>()?.UnCollapseOrToggle(),
        });

        System.CommandManager.RegisterCommand(new ToggleCommandHandler
        {
            BaseActivationPath = "/questlist",
            EnableDelegate = _ => System.WindowManager.OpenOrCreateUnique<QuestListWindow>(WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn),
            DisableDelegate = _ => System.WindowManager.GetWindow<QuestListWindow>()?.Close(),
            ToggleDelegate = _ => System.WindowManager.GetWindow<QuestListWindow>()?.UnCollapseOrToggle(),
        });

        System.CommandManager.RegisterCommand(new ToggleCommandHandler
        {
            BaseActivationPath = "/flaglist",
            EnableDelegate = _ => System.WindowManager.OpenOrCreateUnique<FlagHistoryWindow>(WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn),
            DisableDelegate = _ => System.WindowManager.GetWindow<FlagHistoryWindow>()?.Close(),
            ToggleDelegate = _ => System.WindowManager.GetWindow<FlagHistoryWindow>()?.UnCollapseOrToggle(),
        });
    }

    private unsafe void OpenMapWindow() => AgentMap.Instance()->Show();

    private static void OnFrameworkUpdate(IFramework framework)
    {
        // 其他執行緒（IPC 端點）只設存檔旗標，這裡在框架執行緒上真的寫檔。
        SystemConfig.FlushPendingSave();
        System.RouteOverlayController.Update();
    }

    public void Dispose()
    {
        Service.Framework.Update -= OnFrameworkUpdate;

        System.MapWindow.OnClose();

        try {
            CloseTransientWindows();
            System.WindowManager.Dispose();
        }
        catch (Exception exception) {
            // 視窗收尾失敗不可以擋住後面的 IPC 退註冊與 hook 釋放。
            Service.Log.Error(exception, "[Mappy] 卸載時關閉視窗失敗，其餘清理照常進行。");
        }

        // Framework.Update 已退訂，RequestSave 不會再被 flush：卸載時直接存一次。
        SystemConfig.Save();

        System.VnavmeshIpc.Dispose();
        System.RouteOverlayController.Dispose();
        System.MarkerIpcController.Dispose();
        System.IntegrationsController.Dispose();
        System.AreaMapController.Dispose();
        System.FlagController.Dispose();
        System.MapRenderer.Dispose();

        Service.PluginInterface.UiBuilder.OpenMainUi -= OpenMapWindow;
    }

    // KamiLib WindowManager.Dispose 直接列舉 WindowSystem 的清單呼叫 OnClose，而清單類視窗的 OnClose 會把自己移出清單
    // ＝列舉中改集合而擲例外。先用複本關掉常駐視窗以外的視窗，留給它列舉的只剩 OnClose 不改清單的那兩個。
    private static void CloseTransientWindows()
    {
        foreach (var window in System.WindowManager.GetWindows<KamiLib.Window.Window>().ToArray()) {
            if (ReferenceEquals(window, System.MapWindow) || ReferenceEquals(window, System.ConfigWindow)) continue;

            window.OnClose();
        }
    }
}