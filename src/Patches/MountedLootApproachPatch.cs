using HarmonyLib;
using Kingmaker.UnitLogic.Commands;
using UnityEngine;

namespace WrathAccess.Patches
{
    [HarmonyPatch(typeof(UnitMoveTo), "GetTargetPoint")]
    internal static class MountedLootApproachPatch
    {
        private static void Postfix(UnitMoveTo __instance, ref Vector3 __result)
        {
            // The corpse's ragdoll can settle away from its entity position. Follow the rider's
            // collider-based loot point, as the game already does for mounted object interactions.
            if (Main.Enabled && __instance.RiderCommand is UnitLootUnit loot)
                __result = loot.ApproachPoint;
        }
    }
}
