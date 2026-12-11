using HarmonyLib;
using Kingmaker;

namespace WrathAccess.Patches
{
    [HarmonyPatch(typeof(Player), nameof(Player.GetRespecCost))]
    internal static class RespecCostPatch
    {
        private static void Postfix(ref int __result)
        {
            // Dialogue, affordability checks, and payment share this price.
            if (__result > 0 && Main.Enabled && Cheats.CheapRespecs)
                __result = 1000;
        }
    }
}
