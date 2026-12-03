using System.Collections.Generic;
using HarmonyLib;
using RealisticSoundPlus.AudioEngineV2;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;

namespace RealisticSoundPlus.Patches
{
    // The character's sound component writes its main emitter's VolumeMultiplier on EVERY frame (back to 1, or x0.98
    // while dampeners slow a drift - MyCharacterSoundComponent.PlayStateSound), and the emitter passes that straight
    // to the playing voice. That wiped the mod's air-pressure level on the jetpack / movement sound every frame until
    // the mod's next 50 ms pass: x0.07 <-> x0.98 flutter in a near-vacuum room (Pete's log, 2026-12-02).
    // Right after the game's write, put the mod's gain back on top of the game's value (the game's value is the base).
    [HarmonyPatch(typeof(MyCharacterSoundComponent), "PlayStateSound")]
    internal static class CharacterSoundVolumePatch
    {
        private static readonly AccessTools.FieldRef<MyCharacterSoundComponent, List<MyEntity3DSoundEmitter>> Emitters =
            AccessTools.FieldRefAccess<MyCharacterSoundComponent, List<MyEntity3DSoundEmitter>>("m_soundEmitters");

        private static void Postfix(MyCharacterSoundComponent __instance)
        {
            try
            {
                List<MyEntity3DSoundEmitter> emitters = Emitters(__instance);
                if (emitters == null)
                    return;

                for (int i = 0; i < emitters.Count; i++)
                    V2PlayerFilterRuntime.ReapplyGainAfterGameWrite(emitters[i]);
            }
            catch
            {
            }
        }
    }
}
