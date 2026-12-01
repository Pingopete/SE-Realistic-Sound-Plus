using System;
using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using RealisticSoundPlus.Patches;
using Sandbox.Graphics.GUI;
using Sandbox.ModAPI;
using VRage.Input;
using VRage.Utils;

namespace RealisticSoundPlus
{
    // The plugin's actual implementation ("the logic"). It is NOT the type the plugin loader instantiates - that is
    // BootstrapPlugin (HotReloadBootstrap.cs), which loads this assembly from bytes and drives Init/Update/Dispose
    // here, so a rebuilt copy can be swapped in while the game runs. The bootstrap binds to this class BY NAME:
    // keep the type name, the three lifecycle methods, and the static hot-reload members below stable.
    public sealed class Plugin : IDisposable
    {
        public const string HarmonyId = "pete.realistic-sound-plus";

        private Harmony _harmony;
        private bool _disposed;
        private int _settingsPollFrame;
        private object _lastSession;
        // After a HOT load (not the first load) trace the first few Updates step by step into the game log, so a
        // freeze on the frame after a reload pinpoints the step it stopped in.
        private int _traceUpdates = LoadGeneration > 1 ? 3 : 0;

        private void Trace(string step)
        {
            MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] hot-load trace (updates left " + _traceUpdates + "): " + step);
        }

        // ---- hot-reload contract (set / read by BootstrapPlugin through reflection) -------------------------------
        private static bool _hotReloadRequested;

        // True when this copy was started by the bootstrap from the swappable logic DLL.
        public static bool HostedByBootstrap { get; set; }

        // Build time of the DLL this copy was loaded from (a byte-loaded assembly has no file location of its own).
        public static string BuildStamp { get; set; }

        // How many times the logic has been (re)loaded this game run; 1 = first load.
        public static int LoadGeneration { get; set; }

        public static void RequestHotReload()
        {
            _hotReloadRequested = true;
        }

        public static bool ConsumeHotReloadRequest()
        {
            if (!_hotReloadRequested)
                return false;

            _hotReloadRequested = false;
            return true;
        }

        public void Init(object gameInstance)
        {
            MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Loading realistic-audio correction plugin (build " + (BuildStamp ?? "?") + ", load #" + LoadGeneration + ").");

            SettingsManager.LoadOrCreate();
            AudioPatchRuntime.ResetForSession("plugin init");

            _harmony = new Harmony(HarmonyId);
            _harmony.PatchAll(typeof(Plugin).Assembly);

            MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Loaded. Baseline mode: preserve vanilla realistic audio and vacuum silence.");
        }

        public void Update()
        {
            bool trace = _traceUpdates > 0;
            if (trace) Trace("update begin");
            ResetAudioRuntimeIfSessionChanged();
            if (trace) Trace("session reset checked");
            SettingsCommands.TryRegister();
            PollMenuHotkey();
            AudioEngineV2Runtime.Update();
            if (trace) Trace("engine runtime updated");
            V2ConnectorImpactAudio.Update();
            V2BlockEmitterReposition.Update();
            AudioVoiceCatalog.Update();
            if (trace) Trace("voice catalog updated");
            V2DebugLog.Update();
            V2SoundLedger.Update();
            V2SessionLog.Update();
            if (trace) Trace("logs updated");
            V2AuxOcclusionDebugOverlay.Draw();
            V2PlayerEnvironmentTelemetry.DrawReverbRayDebug();
            V2PlayerEnvironmentTelemetry.DrawEnvMapDebug();
            AudioDebugOverlay.Draw();
            FilterDebugOverlay.Draw();
            if (trace)
            {
                Trace("update end");
                _traceUpdates--;
            }

            if (++_settingsPollFrame >= 300)
            {
                _settingsPollFrame = 0;
                SettingsManager.ReloadIfChanged();
            }
        }

        // Ctrl+R toggles the settings menu (no chat command needed). Only while in a world, and only when the game
        // itself has focus (or our menu is already open) - so it never fires while typing in chat, the terminal, etc.
        private static void PollMenuHotkey()
        {
            try
            {
                IMyInput input = MyInput.Static;
                if (input == null || !input.IsNewKeyPressed(MyKeys.R))
                    return;
                if (!input.IsAnyCtrlKeyPressed() || input.IsAnyShiftKeyPressed() || input.IsAnyAltKeyPressed())
                    return;
                if (MyAPIGateway.Session == null)
                    return;

                if (!RspSettingsMenu.IsOpen)
                {
                    MyGuiScreenBase focus = MyScreenManager.GetScreenWithFocus();
                    if (focus != null && !string.Equals(focus.GetType().Name, "MyGuiScreenGamePlay", StringComparison.Ordinal))
                        return;
                }

                RspSettingsMenu.Toggle();
            }
            catch
            {
            }
        }

        private void ResetAudioRuntimeIfSessionChanged()
        {
            object session = MyAPIGateway.Session;
            if (ReferenceEquals(session, _lastSession))
                return;

            _lastSession = session;
            AudioPatchRuntime.ResetForSession(session == null ? "session cleared" : "session started");
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            try
            {
                // Each step is logged as it completes: if an unload ever hangs or misbehaves, the last line names it.
                RspSettingsMenu.CloseIfOpen();
                SettingsCommands.Unregister();
                MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] unload: menu closed, chat unregistered; removing game patches");
                _harmony?.UnpatchAll(HarmonyId);
                MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] unload: patches removed; detaching block reverbs");
                // Take every DSP object this copy attached out of the audio engine BEFORE the runtime reset drops its
                // references to them - on a hot reload this assembly is replaced, and nothing of it may be left
                // running on the audio thread.
                V2MotionLag.Clear();
                V2GlobalReverbRuntime.ShutdownForUnload("plugin dispose");
                MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] unload: block reverbs detached; resetting runtime");
                AudioPatchRuntime.ResetForSession("plugin dispose");
                V2SessionLog.FlushNow();
                // The text debug log is normally flushed from Update, which never runs again for this copy: flush it
                // here or every teardown event above is lost (it was, on the first hot reload).
                V2DebugLog.FlushNow();
                MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Unloaded.");
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLine("[RealisticSoundPlus] Error during unload: " + ex);
            }
        }
    }
}
