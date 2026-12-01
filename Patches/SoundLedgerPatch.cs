using System;
using System.Reflection;
using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Utils;

namespace RealisticSoundPlus.Patches
{
    // Sound-ledger play hooks. The ledger otherwise POLLS the playing-voice lists 4x a second, which misses anything
    // shorter than a tick (door clunks, impacts, tool hits, UI blips). These two postfixes sit on the engine's single
    // choke point for starting a voice - MyXAudio2.PlaySound / GetSound - so EVERY sound the game starts (2D or 3D,
    // emitter or not) is reported once, with the voice it was given. Observe-only: they never alter the call.
    //
    // PlaySound/GetSound can run on parallel update threads, so the postfix only queues; the ledger drains it on the
    // game thread. Both fail soft: if the engine signature changes the patch is skipped and the ledger keeps polling.
    internal static class SoundLedgerPatchSupport
    {
        private static bool _disabled;
        private static bool _loggedMissing;

        public static MethodBase Resolve(string methodName, int parameterCount)
        {
            try
            {
                Type type = AccessTools.TypeByName("VRage.Audio.MyXAudio2");
                if (type == null)
                {
                    try
                    {
                        type = Assembly.Load("VRage.Audio").GetType("VRage.Audio.MyXAudio2", false);
                    }
                    catch
                    {
                        type = null;
                    }
                }

                if (type != null)
                {
                    MethodInfo[] methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo method = methods[i];
                        // The class-level method (not the explicit IMyAudio interface forwarder, whose name is
                        // "VRage.Audio.IMyAudio.PlaySound") with the full parameter list.
                        if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
                            continue;

                        ParameterInfo[] parameters = method.GetParameters();
                        if (parameters.Length == parameterCount && parameters[0].ParameterType == typeof(MyCueId))
                            return method;
                    }
                }
            }
            catch
            {
            }

            if (!_loggedMissing)
            {
                _loggedMissing = true;
                MyLog.Default.WriteLine("[RealisticSoundPlus] Sound ledger play hook skipped: VRage.Audio.MyXAudio2." + methodName + " not found (ledger falls back to polling).");
            }

            return null;
        }

        public static void Report(object voice, MyCueId cue, IMy3DSoundEmitter emitter, MySoundDimensions dimensions, string via)
        {
            if (_disabled)
                return;

            try
            {
                V2SoundLedger.OnVoiceStarted(voice, cue, emitter, dimensions == MySoundDimensions.D2 ? "2d" : "3d", via);
            }
            catch (Exception ex)
            {
                _disabled = true;
                MyLog.Default.WriteLine("[RealisticSoundPlus] Sound ledger play hook disabled: " + ex.Message);
            }
        }
    }

    // MySourceVoice PlaySound(MyCueId, IMy3DSoundEmitter, MySoundDimensions, bool, bool, bool)
    [HarmonyPatch]
    internal static class SoundLedgerPlaySoundPatch
    {
        private static MethodBase _target;

        private static bool Prepare()
        {
            _target = SoundLedgerPatchSupport.Resolve("PlaySound", 6);
            return _target != null;
        }

        private static MethodBase TargetMethod()
        {
            return _target;
        }

        private static void Postfix(object __result, MyCueId __0, IMy3DSoundEmitter __1, MySoundDimensions __2)
        {
            if (V2SoundLedger.Active)
                SoundLedgerPatchSupport.Report(__result, __0, __1, __2, "play");
        }
    }

    // MySourceVoice GetSound(MyCueId, out int, IMy3DSoundEmitter, MySoundDimensions, bool)
    [HarmonyPatch]
    internal static class SoundLedgerGetSoundPatch
    {
        private static MethodBase _target;

        private static bool Prepare()
        {
            _target = SoundLedgerPatchSupport.Resolve("GetSound", 5);
            return _target != null;
        }

        private static MethodBase TargetMethod()
        {
            return _target;
        }

        private static void Postfix(object __result, MyCueId __0, IMy3DSoundEmitter __2, MySoundDimensions __3)
        {
            if (V2SoundLedger.Active)
                SoundLedgerPatchSupport.Report(__result, __0, __2, __3, "get");
        }
    }
}
