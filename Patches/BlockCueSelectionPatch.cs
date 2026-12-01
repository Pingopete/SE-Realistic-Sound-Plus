using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using Sandbox.Game.Entities;
using VRage.Audio;

namespace RealisticSoundPlus.Patches
{
    // One recording per block sound.
    //
    // In realistic-sound mode the game keeps TWO recordings of most block sounds - a bright "Arc*" one and a pre-muffled
    // "Real*" one, each with its own base volume - and MyEntity3DSoundEmitter.SelectCue swaps between them on its own
    // on/off test (listener in void or not). Every looping emitter re-runs that test each update and RESTARTS the
    // sound when the answer changes. So at the moment the game decided a pressurising room had stopped being "void"
    // (about 1.8 s after the mod's own pressure had already reached full, in Pete's log of 2026-12-01) every block
    // sound jumped to a different recording: Hangar Airlock AirVent x2.2 louder and bright, Assembler x1.65,
    // Refinery x0.45 - "restarts at an unmuffled level, either loud or quiet". The mod's smooth pressure curve cannot
    // survive a hard sample swap underneath it.
    //
    // For block sounds the mod governs (V2PlayerFilterRuntime.GovernsBlockEmitter) the choice is therefore taken away
    // from the game: always the arcade recording, never "realistic" (which also removes the game's
    // RealisticVolumeChange step). All muffling - air pressure, walls, hull path, helmet - is then the mod's, applied
    // continuously to one unchanging recording. Engine, player and UI sounds are left to the game.
    [HarmonyPatch(typeof(MyEntity3DSoundEmitter), "SelectCue")]
    internal static class BlockCueSelectionPatch
    {
        private static bool Prefix(MyEntity3DSoundEmitter __instance, MySoundPair sound, ref MyCueId __result, ref bool ___m_realistic)
        {
            try
            {
                if (sound == null || !V2PlayerFilterRuntime.GovernsBlockEmitter(__instance, sound))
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
