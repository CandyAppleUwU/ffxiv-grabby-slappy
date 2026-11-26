using System;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace GrabbySlappy;

[Serializable]
public sealed class Settings : IPluginConfiguration {
    public int Version { get; set; } = 3;
    public bool Enabled = true;
    public bool InGpose = true, InDuty;   // also works in GPose / in duties (never in combat)
    public int Key = (int)VirtualKey.MENU;      // hold this to grab / slap (Alt to start)
    public int GroupKey = (int)VirtualKey.CONTROL; // hold this instead to grab / slap both cheeks or both breasts at once
    public float MaxDistance = 4.5f;            // camera to body, metres (times the character's size)
    public float Strength = 1f;                 // slap and grab size
    public float PullLimit = 1f;                // how far a grab may drag (times each part's limit)
    public float Bounce = 1f;                   // spring speed, 100% at most (lower = slower, heavier wobble)
    public bool Butt = true, Breasts = true, Belly = true, Thighs = true, Penis = true, Balls = true;
    public bool Self = true, Others = true;
    public bool RueBelly;                      // belly: the iv_fukubu_phys soft bones instead of j_sebo_a
    public bool ThighJiggleBones;              // thighs: the iv_daitai_phys soft bones instead of j_asi_a
    public bool ShowCircles;            // false: nothing is drawn, the parts can still be grabbed and slapped
    public float ClickTime = 0.18f;             // a press shorter than this is a slap, longer is a grab

    // the belly / thighs are on with either their vanilla bones or their soft-bone option
    public bool ZoneOn(ZoneKind kind) => kind switch {
        ZoneKind.Butt => Butt, ZoneKind.Breasts => Breasts, ZoneKind.Belly => Belly || RueBelly, ZoneKind.Thighs => Thighs || ThighJiggleBones,
        ZoneKind.Penis => Penis, _ => Balls,
    };
}

/// <summary>
/// Slappy &amp; Grabby: hold a key, then click a part of a character to slap it or hold the click to grab and pull it.
/// It springs back with a jiggle. Only you see it (nothing is sent to anyone).
/// </summary>
public sealed partial class Plugin : IDalamudPlugin {
    [PluginService] public static IDalamudPluginInterface Interface { get; private set; } = null!;
    [PluginService] public static ICommandManager Commands { get; private set; } = null!;
    [PluginService] public static IObjectTable Objects { get; private set; } = null!;
    [PluginService] public static IPluginLog Log { get; private set; } = null!;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IKeyState Keys { get; private set; } = null!;
    [PluginService] public static IGameInteropProvider Interop { get; private set; } = null!;
    [PluginService] public static ISigScanner Scanner { get; private set; } = null!;
    [PluginService] public static IClientState Client { get; private set; } = null!;
    [PluginService] public static ICondition Conditions { get; private set; } = null!;

    // every name it answers to (all open the settings)
    private static readonly string[] CommandNames = { "/slappy", "/grabby", "/slappygrabby", "/slappyandgrabby", "/slappy&grabby" };
    // the game's render call, after animation has posed the characters (the same place Customize+ edits bones)
    private const string RenderSignature = "E8 ?? ?? ?? ?? 48 81 C3 ?? ?? ?? ?? BF ?? ?? ?? ?? 33 ED";
    private delegate nint RenderDelegate(nint a1, nint a2, nint a3, int a4);

    private readonly Settings config;
    private readonly WindowSystem windows = new("GrabbySlappy");
    private readonly SettingsWindow settingsWindow;
    internal readonly Window tuningWindow;
    private Hook<RenderDelegate>? renderHook;
    private string hookProblem = string.Empty;

    public Plugin() {
        config = Interface.GetPluginConfig() as Settings ?? new Settings();
        // vanilla and soft-bone belly / thighs are one or the other
        if(config.RueBelly && config.Belly) { config.Belly = false; Save(); }
        if(config.ThighJiggleBones && config.Thighs) { config.Thighs = false; Save(); }
        if(config.Version < 2) {
            // circles start hidden now
            config.ShowCircles = false;
            config.Version = 2;
            Save();
        }
        if(config.Version < 3) {
            // duties start off now
            config.InDuty = false;
            config.Version = 3;
            Save();
        }
        settingsWindow = new SettingsWindow(this);
        windows.AddWindow(settingsWindow);
        tuningWindow = new TuningWindow(this);
        windows.AddWindow(tuningWindow);
        // Dalamud hides plugin drawing in GPose by default - and the grab / slap overlay is drawing, so keep it on there
        Interface.UiBuilder.DisableGposeUiHide = true;
        Interface.UiBuilder.DisableCutsceneUiHide = true;   // and in cutscenes
        Interface.UiBuilder.Draw += OnDraw;
        Interface.UiBuilder.OpenMainUi += OpenSettings;
        Interface.UiBuilder.OpenConfigUi += OpenSettings;
        foreach(var name in CommandNames)
            Commands.AddHandler(name, new CommandInfo((_, args) => {
                if(args.Trim().Equals("tuning", StringComparison.OrdinalIgnoreCase) || args.Trim().Equals("debug", StringComparison.OrdinalIgnoreCase))
                    tuningWindow.Toggle();
                else settingsWindow.Toggle();
            }) {
                HelpMessage = "Open Slappy & Grabby settings (add \"tuning\" for the tuning window).",
                ShowInHelp = name == CommandNames[0],
            });
        try {
            var address = Scanner.ScanText(RenderSignature);
            renderHook = Interop.HookFromAddress<RenderDelegate>(address, OnRender);
            renderHook.Enable();
        } catch(Exception ex) {
            hookProblem = "Couldn't hook into the game's rendering (a game update may have moved it). Grabbing is off.";
            Log.Error(ex, "Render hook failed.");
        }
    }

    public void Dispose() {
        foreach(var name in CommandNames) Commands.RemoveHandler(name);
        Interface.UiBuilder.Draw -= OnDraw;
        Interface.UiBuilder.OpenMainUi -= OpenSettings;
        Interface.UiBuilder.OpenConfigUi -= OpenSettings;
        renderHook?.Disable();
        renderHook?.Dispose();
        windows.RemoveAllWindows();
    }

    private void OpenSettings() => settingsWindow.IsOpen = true;
    internal void Save() => Interface.SavePluginConfig(config);

    private void OnDraw() {
        try {
            UpdateInteraction();
        } catch(Exception ex) {
            Log.Error(ex, "Slappy & Grabby interaction failed.");
            EndGrab();
        }
        windows.Draw();
    }

    private nint OnRender(nint a1, nint a2, nint a3, int a4) {
        try {
            StepAndApply();
        } catch(Exception ex) {
            Log.Error(ex, "Slappy & Grabby bone update failed; stopping it.");
            hookProblem = "The bone update failed and was switched off. See /xllog.";
            renderHook?.Disable();
        }
        return renderHook!.Original(a1, a2, a3, a4);
    }
}
