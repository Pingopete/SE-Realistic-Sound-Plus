using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using Sandbox.Game.Entities;
using VRage.Audio;

namespace RealisticSoundPlus.Patches
{
    // One recording per sound.
    //
    // In realistic-sound mode the game keeps TWO recordings of most sounds - a bright "Arc*" one and a pre-muffled
    // "Real*" one, each with its own base volume - and MyEntity3DSoundEmitter.SelectCue swaps between them on its own
    // on/off test (listener in void or not). Every looping emitter re-runs that test each update and RESTARTS the
    // sound when the answer changes. So at the moment the game decided a pressurising room had stopped being "void"
    // every sound jumped to a different recording: block machinery (Hangar Airlock AirVent x2.2 louder and bright,
    // Assembler x1.65, Refinery x0.45, Pete's log 2026-12-01) and, until this was widened from blocks, the player's
    // own jetpack (RealPlayJetRun 0.15 -> ArcPlayJetRun 0.2, restarted mid-ramp, 2026-12-02), footsteps, jump and
    // landing. The mod's smooth pressure curve cannot survive a hard sample swap underneath it.
    //
    // For every emitter whose sound the mod filters (V2PlayerFilterRuntime.GovernsEmitter: blocks, the character,
    // hand tools, other world emitters - never engines or UI) the choice is taken away from the game: always the
    // arcade recording, never "realistic" (which also removes the game's RealisticVolumeChange step). All muffling -
    // air pressure, walls, hull path, helmet - is then the mod's, applied continuously to one unchanging recording.
    // HUD sounds (MyGuiAudio) are not emitter sounds and keep the game's choice.
    [HarmonyPatch(typeof(MyEntity3DSoundEmitter), "SelectCue")]
    internal static class BlockCueSelectionPatch
    {
        private static bool Prefix(MyEntity3DSoundEmitter __instance, MySoundPair sound, ref MyCueId __result, ref bool ___m_realistic)
        {
            try
            {
                if (sound == null || !V2PlayerFilterRuntime.GovernsEmitter(__instance, sound))
                    return true;

                MyCueId arcade = sound.Arcade;
                if (arcade.IsNull)
                    return true;

                ___m_realistic = false;
                __result = arcade;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
