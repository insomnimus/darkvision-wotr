using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker.Controllers.Units;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.UnitLogic.Parts;
using WrathAccess.Exploration;

namespace WrathAccess.Patches
{
    [HarmonyPatch(typeof(SaddledUnitController), "TickDelegateRiderToMount")]
    internal static class MountedAttackPatch
    {
        private static readonly ConditionalWeakTable<UnitAttack, object> KeyboardAttacks =
            new ConditionalWeakTable<UnitAttack, object>();

        internal static void NoteKeyboardAttack(UnitAttack attack)
        {
            KeyboardAttacks.GetOrCreateValue(attack);

            // Vanilla can merge a retry into the pending rider attack. Release its old linked
            // Gore command on that explicit retry if neither has started and Gore is still out of reach.
            if (!attack.IsStarted && attack.MountCommand is UnitAttack { IsStarted: false } mountAttack
                && mountAttack.RiderCommand == attack && mountAttack.ShouldUnitApproach
                && ShouldSkipMountAttack(attack, mountAttack.Executor))
            {
                attack.AddMountCommand(null);
                mountAttack.AddRiderCommand(null);
                mountAttack.Interrupt();
            }
        }

        private static bool Prefix(UnitPartRider riderPart, UnitPartSaddled mountPart)
        {
            if (!Main.Enabled || !CombatMode.InTurnBased) return true;

            // Use the same first command as the vanilla delegation, including preceding non-attacks.
            var command = riderPart.Owner.Commands.Raw.FirstOrDefault(c =>
                c != null && !c.IsActed && c is not UnitAttackOfOpportunity);
            if (command is not UnitAttack attack || !KeyboardAttacks.TryGetValue(attack, out _)
                || attack.MountCommand != null)
                return true;

            return !ShouldSkipMountAttack(attack, mountPart.Owner);
        }

        // An in-range keyboard attack has no approach path. Adding an out-of-range mount attack
        // would make the rider wait for a walk that the keyboard order never requested.
        private static bool ShouldSkipMountAttack(UnitAttack attack, UnitEntityData mount)
        {
            var target = attack.TargetUnit;
            if (attack.IsCharge || target?.View == null || mount.View == null || attack.ShouldUnitApproach)
                return false;

            float reach = UnitAttack.GetApproachRadius(mount.GetFirstWeapon(), mount, target);
            return !UnitCommand.IsUnitCloseEnough(attack.ApproachPoint, mount.Position,
                mount.EyePosition, reach, attack.NeedLoS, attack.GetTargetLOSObjectFudgeRadius());
        }
    }
}
