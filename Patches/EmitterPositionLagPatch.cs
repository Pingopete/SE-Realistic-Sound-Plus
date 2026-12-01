using System;
using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using Sandbox.Game.Entities;
using VRage.Utils;
using VRageMath;

namespace RealisticSoundPlus.Patches
{
    // Corrects where the game THINKS every 3D sound is while the listener is moving fast.
    //
    // The audio engine places the listener at the origin and positions each emitter at
    // MyEntity3DSoundEmitter.SourcePosition = (entity centre - MySector.MainCamera.Position), or the camera-relative
    // vector SetPosition stored. That is evaluated in MySandboxGame.Update (UpdateSound, right after the plugin
    // update) - but the camera is only refreshed later, while preparing the draw. So during the sound update the
    // entities are at THIS frame's positions and the camera is still at LAST frame's: every emitter comes out shifted
    // by one simulation step of the camera's motion (V2MotionLag.Offset). Invisible at rest; at 395 m/s it is 6.5 m,
    // enough to move a vent beside you to somewhere ahead of you and audibly change its pan and distance falloff.
    //
    // Subtracting that one-step offset gives the true listener-relative position. Nothing is touched while the
    // offset is zero (stationary, or the compensation setting is off), so normal play is byte-for-byte unchanged.
    [HarmonyPatch(typeof(MyEntity3DSoundEmitter), nameof(MyEntity3DSoundEmitter.SourcePosition), MethodType.Getter)]
    internal static class EmitterPositionLagPatch
    {
        private static bool _disabled;

        private static void Postfix(ref Vector3D __result)
        {
            if (_disabled)
                return;

            try
            {
                // Zero means "no position" to callers (IsReliablePhysicalEmitter etc.): leave it meaning that.
                if (V2MotionLag.TryGetOffset(out Vector3D offset) && __result != Vector3D.Zero)
                    __result -= offset;
            }
            catch (Exception ex)
            {
                _disabled = true;
                MyLog.Default.WriteLine("[RealisticSoundPlus] Emitter position lag correction disabled: " + ex.Message);
            }
        }
    }
}
