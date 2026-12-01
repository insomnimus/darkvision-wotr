using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker.Controllers.Units;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.TurnBasedMode;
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

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            // Intercept only the game's newly constructed mount attacks, before it links and
            // runs them. Leave the rest of the delegation and its action checks to Owlcat.
            var code = instructions.ToList();
            var addRider = AccessTools.Method(typeof(UnitCommand), nameof(UnitCommand.AddRiderCommand));
            var select = AccessTools.Method(typeof(MountedAttackPatch), nameof(SelectMountCommand));
            var sites = Enumerable.Range(0, code.Count - 2).Where(i =>
                code[i].opcode == OpCodes.Newobj && code[i].operand is ConstructorInfo ctor
                && ctor.DeclaringType == typeof(UnitAttack) && code[i + 2].Calls(addRider)).ToArray();
            if (sites.Length == 0)
                Main.Log?.Error("Mounted attack patch could not find the mount attack constructor.");

            foreach (int site in sites.Reverse())
                code.Insert(site + 3, new CodeInstruction(OpCodes.Call, select));
            return code;
        }

        private static UnitCommand SelectMountCommand(UnitCommand mountCommand)
        {
            if (!Main.Enabled || !CombatMode.InTurnBased
                || mountCommand.RiderCommand is not UnitAttack attack || attack.IsCharge
                || !KeyboardAttacks.TryGetValue(attack, out _) || !attack.ShouldUnitApproach)
                return mountCommand;

            var target = attack.TargetUnit;
            var mount = attack.Executor.RiderPart?.SaddledUnit;
            if (target?.View == null || mount?.View == null) return mountCommand;

            var points = PathVisualizer.Instance?.CurrentPathForUnit(mount.View)?.vectorPath;
            if (points == null || points.Count == 0) return mountCommand;

            var end = points[points.Count - 1];
            float reach = UnitAttack.GetApproachRadius(mount.GetFirstWeapon(), mount, target);
            var eye = end + (mount.EyePosition - mount.Position);
            if (!UnitCommand.IsUnitCloseEnough(attack.ApproachPoint, end, eye, attack.ApproachRadius,
                    attack.NeedLoS, attack.GetTargetLOSObjectFudgeRadius())
                || UnitCommand.IsUnitCloseEnough(attack.ApproachPoint, end, eye, reach,
                    attack.NeedLoS, attack.GetTargetLOSObjectFudgeRadius()))
                return mountCommand;

            // The path ends at the rider's weapon reach. Use vanilla's movement-only proxy so
            // the boar can carry the rider there without waiting to land its own shorter attack.
            return new UnitMoveTo(attack.ApproachPoint, attack.ApproachRadius);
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
