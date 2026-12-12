using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Tutorial;
using Locations.Alushenyrra;
using Pathfinding;
using UnityEngine;

namespace WrathAccess.Exploration
{
    /// <summary>Keeps walkable layouts for camera-driven obstacles in Alushinyrra and the tower puzzle.</summary>
    internal static class AlushinyrraLayout
    {
        private const string LowerCity = "AlushinyrraLowerCity";
        private const string MiddleCity = "AlushinyrraMediumCity";
        private const string UpperCity = "AlushinyrraHigherCity";
        private const string Tower = "StorytellerTower";
        private const string TowerPuzzleScene = "StorytellerTower_F2_Puzzle_Mechanics";
        private const string First = "FirstState";
        private const string Second = "SecondState";

        private static readonly Dictionary<string, Dictionary<string, string>> OpenStates =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                [LowerCity] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["HorizontalMovingHouse"] = First,
                    ["HorizontalMovingHouse2"] = First,
                    ["MovingHouseWithStairs"] = First,
                    ["SmallMovingHouse"] = First,
                    ["SmallMovingHouse2"] = First,
                    ["SmallMovingHouse3"] = First,
                    ["SmallMovingHouse4"] = First,
                    ["RotatingBattlebliss"] = First,
                },
                [MiddleCity] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["BigNorthernIsland"] = First,
                    ["Mainland"] = First,
                    ["MainlandAndWesternIsland"] = First,
                    ["NorthernIslandHouse"] = Second,
                    ["WesternIsland"] = First,
                    ["WesternIslandHouse"] = First,
                },
                [UpperCity] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["MainIsland_FromStorytellerIsland"] = First,
                    ["MainIsland_FromVellexiaIsland"] = First,
                    ["StorytellerIsland"] = First,
                    ["VellexiaIsland"] = First,
                },
                [Tower] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["UpperBridges"] = "BridgesState01",
                    ["LowerBridges"] = "BridgesState02",
                    ["Platform01"] = "PlatformBottomState",
                    ["Platform02"] = "PlatformBottomState",
                    ["Platform03"] = "PlatformTopState",
                    ["Platform04"] = "PlatformBottomState",
                    // The upper-floor loot is on the lowered lift and the two level bridges.
                    ["Platform05"] = "PlatformBottomState",
                    ["RotatingBridge1"] = "BridgeRotateState01",
                    ["RotatingBridge2"] = "BridgeRotateState01",
                },
            };

        private static readonly AccessTools.FieldRef<IsleStateControllerView, Animator> IsleAnimator =
            AccessTools.FieldRefAccess<IsleStateControllerView, Animator>("m_IsleAnimator");
        private static readonly AccessTools.FieldRef<IsleStateControllerView, AnimatorState[]> IsleStates =
            AccessTools.FieldRefAccess<IsleStateControllerView, AnimatorState[]>("m_States");
        private static readonly Func<IsleStateControllerView, string, bool> SetState =
            AccessTools.MethodDelegate<Func<IsleStateControllerView, string, bool>>(
                AccessTools.Method(typeof(IsleStateControllerView), "SetState"));
        private static readonly Func<IsleStateControllerView, Vector3, bool> ContainsPosition =
            AccessTools.MethodDelegate<Func<IsleStateControllerView, Vector3, bool>>(
                AccessTools.Method(typeof(IsleStateControllerView), "ContainsPosition"));
        private static readonly Action<IsleStateControllerView> UpdateAnimatorState =
            AccessTools.MethodDelegate<Action<IsleStateControllerView>>(
                AccessTools.Method(typeof(IsleStateControllerView), "UpdateAnimatorState"));

        private static Dictionary<IsleStateControllerView, bool> _frozen =
            new Dictionary<IsleStateControllerView, bool>();
        private static readonly Dictionary<IsleStateControllerView, (Animator Animator, int StateHash)> TowerPoses =
            new Dictionary<IsleStateControllerView, (Animator Animator, int StateHash)>();
        private static readonly Dictionary<NavmeshCut, IsleStateControllerView> TowerCuts =
            new Dictionary<NavmeshCut, IsleStateControllerView>();

        internal static bool HasLayout(string area) => area != null && OpenStates.ContainsKey(area);

        internal static void Release()
        {
            if (_frozen.Count == 0) return;
            foreach (var entry in TowerCuts)
            {
                var cut = entry.Key;
                var isle = entry.Value;
                if (cut == null || isle == null) continue;
                var animator = IsleAnimator(isle);
                if (animator == null) continue;
                var current = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
                var state = Array.Find(IsleStates(isle), s => s.AnimatorHash == current);
                cut.enabled = state != null && Array.IndexOf(state.NavmeshCuts, cut) >= 0;
            }
            TowerCuts.Clear();
            TowerPoses.Clear();
            var released = _frozen;
            _frozen = new Dictionary<IsleStateControllerView, bool>();
            foreach (var entry in released)
            {
                var isle = entry.Key;
                if (isle == null) continue;
                var animator = IsleAnimator(isle);
                if (animator == null) continue;
                animator.keepAnimatorStateOnDisable = entry.Value;
                UpdateAnimatorState(isle);
            }
        }

        internal static bool TowerLayoutChanged(HashSet<IsleStateControllerView> initialized)
        {
            bool changed = false;
            foreach (var entry in TowerPoses)
            {
                if (entry.Key == null || !entry.Key.isActiveAndEnabled) continue;
                var (animator, stateHash) = entry.Value;
                if (animator == null || (!animator.enabled
                    && animator.GetCurrentAnimatorStateInfo(0).shortNameHash == stateHash)) continue;
                changed |= initialized.Remove(entry.Key);
            }
            foreach (var entry in TowerCuts)
                if (entry.Key != null && entry.Key.isActiveAndEnabled && entry.Value != null)
                    changed |= initialized.Remove(entry.Value);
            return changed;
        }

        internal static void Apply(Game game, HashSet<IsleStateControllerView> initialized)
        {
            string area = game.CurrentlyLoadedArea.name;
            if (!OpenStates.TryGetValue(area, out var states)) return;
            bool tower = area == Tower;

            var pending = new List<(IsleStateControllerView Isle, Animator Animator, string State)>();
            var passengers = new List<(UnitEntityData Unit, Transform Pivot, Vector3 Local, Vector3 Before)>();
            foreach (var isle in UnityEngine.Object.FindObjectsOfType<IsleStateControllerView>())
            {
                if (tower && (isle.gameObject.scene.name != TowerPuzzleScene || !states.ContainsKey(isle.name)
                    || IsleStates(isle)?.Length is null or 0)) continue;
                var animator = IsleAnimator(isle);
                if (animator == null || !initialized.Add(isle)) continue;

                // A reload can catch an animator with the previous heading still latched.
                foreach (var parameter in animator.parameters)
                    if (parameter.type == AnimatorControllerParameterType.Bool
                        && (parameter.name == "North" || parameter.name == "West"
                            || parameter.name == "South" || parameter.name == "East"))
                        animator.SetBool(parameter.nameHash, false);

                if (!states.TryGetValue(isle.name, out var state)) continue;
                pending.Add((isle, animator, state));

                // A pre-mod save can have party members on an island in its displaced pose.
                // Keep coordinates relative to the moving floor before any nested pivots move.
                if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash == Animator.StringToHash(state))
                    continue;
                var pivot = animator.transform.Find("Pivot");
                if (pivot == null) continue;
                foreach (var unit in game.Player.PartyAndPets)
                {
                    if (unit?.View == null || !unit.IsInGame || !ContainsPosition(isle, unit.Position)) continue;
                    passengers.Add((unit, pivot, pivot.InverseTransformPoint(unit.Position), unit.Position));
                }
            }

            bool changed = false;
            foreach (var (isle, animator, state) in pending)
            {
                // Some animator controllers fall back to their closed state when the heading
                // booleans are all false. Hold the settled pose. Explicit SetState calls still
                // evaluate the disabled animator with Animator.Update(0).
                if (!_frozen.ContainsKey(isle)) _frozen.Add(isle, animator.keepAnimatorStateOnDisable);
                animator.keepAnimatorStateOnDisable = true;
                bool stateChanged = SetState(isle, state);
                if (tower)
                {
                    int stateHash = Animator.StringToHash(state);
                    // SetState compares the stored state, which can still match after the
                    // animator itself resets during a visibility or cutscene change.
                    if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash != stateHash)
                    {
                        animator.Play(stateHash, 0, 0f);
                        animator.Update(0f);
                        stateChanged = true;
                    }
                    TowerPoses[isle] = (animator, stateHash);
                    stateChanged |= OpenTowerRoutes(isle);
                }
                animator.enabled = false;
                changed |= stateChanged;
            }

            // Recheck the guild after both controllers are settled, including on a reload
            // where the animators may already be in their selected states.
            if (area == MiddleCity && pending.Count != 0)
                game.Player.EtudesSystem.UpdateEtudes();

            if (!changed) return;

            var astar = AstarPath.active;
            astar.navmeshUpdates.ForceUpdate();
            astar.FlushWorkItems();
            RestoreGround(passengers);
            RoomMap.InvalidateNow();
            FrontierModel.Invalidate();
            Scanner.InvalidateTopologyTargets();
        }

        private static bool OpenTowerRoutes(IsleStateControllerView isle)
        {
            // The chosen poses line up with the baked walkways to the levers and upper-floor loot.
            // Keep those walkways open when the native states enable their camera-driven cuts.
            bool changed = false;
            foreach (var state in IsleStates(isle))
                foreach (var cut in state.NavmeshCuts)
                {
                    if (cut == null) continue;
                    TowerCuts[cut] = isle;
                    if (!cut.enabled) continue;
                    cut.enabled = false;
                    changed = true;
                }
            return changed;
        }

        private static void RestoreGround(List<(UnitEntityData Unit, Transform Pivot, Vector3 Local, Vector3 Before)> passengers)
        {
            var best = new Dictionary<UnitEntityData, (Vector3 Point, float Distance)>();
            foreach (var (unit, pivot, local, before) in passengers)
            {
                if (unit.Position != before) continue; // a native state action already moved the unit
                var oldSurface = NavmeshProbe.Sample(before.x, before.z, before.y);
                if (oldSurface.OnNavmesh && Mathf.Abs(oldSurface.Point.y - before.y) < 0.75f) continue;
                var target = pivot.TransformPoint(local);
                if ((target - before).sqrMagnitude < 0.01f) continue;
                var surface = NavmeshProbe.Sample(target.x, target.z, target.y);
                float distance = (surface.Point - target).sqrMagnitude;
                if (surface.OnNavmesh && distance < 1f
                    && (!best.TryGetValue(unit, out var previous) || distance < previous.Distance))
                    best[unit] = (surface.Point, distance);
            }

            foreach (var entry in best)
            {
                var unit = entry.Key;
                unit.View.StopMoving();
                unit.Commands.InterruptMove();
                unit.Position = entry.Value.Point;
            }
        }

        // This is where camera and zone changes issue animator direction commands. Native state
        // changes, collision updates, combat locks and quest actions still use their normal paths.
        [HarmonyPatch(typeof(IsleStateControllerView), "TryRunMovement")]
        private static class CameraMovementPatch
        {
            private static bool Prefix(IsleStateControllerView __instance)
            {
                if (!Main.Enabled) return true;
                string area = Game.Instance?.CurrentlyLoadedArea?.name;
                return area == Tower ? !_frozen.ContainsKey(__instance) : !HasLayout(area);
            }
        }

        [HarmonyPatch(typeof(IsleStateControllerView), "UpdateAnimatorState")]
        private static class IslandAnimatorPatch
        {
            private static bool Prefix(IsleStateControllerView __instance)
                => !Main.Enabled || !_frozen.ContainsKey(__instance);
        }

        [HarmonyPatch(typeof(IsleStateControllerView), "OnDidAttachToData")]
        private static class IslandAttachPatch
        {
            private static void Postfix(IsleStateControllerView __instance)
                => AlushinyrraNavigation.OnIslandAttached(__instance);
        }

        [HarmonyPatch(typeof(IsleStateCondition), "CheckCondition")]
        private static class GuildEntrancePatch
        {
            private static void Postfix(IsleStateCondition __instance, IsleEvaluator ___m_Isle,
                string ___m_State, ref bool __result)
            {
                // The guild's rotation gate normally requires Mainland and WesternIsland
                // to be in opposite poses. The fixed layout puts both in FirstState and
                // has walkable ground at the door. Keep the rest of the etude's gates.
                if (__result || !Main.Enabled || ___m_State != Second
                    || __instance.Owner?.name != "Alushinyrra_MediumCity_AssasinsGuild") return;
                var isle = ___m_Isle.GetValue();
                if (isle != null && isle.name == "WesternIsland" && _frozen.ContainsKey(isle))
                    __result = true;
            }
        }

        [HarmonyPatch(typeof(TutorialSystem), "Trigger")]
        private static class CityTutorialPatch
        {
            private static bool Prefix(BlueprintTutorial __0)
            {
                if (!Main.Enabled) return true;
                switch (__0?.name)
                {
                    case "NewTutorial_40_CameraDemonCity":
                    case "NewTutorial_40_CameraDemonCity_Gamepad":
                    case "NewTutorial_41_CameraDemonCity":
                    case "NewTutorial_41_CameraDemonCity_Gamepad":
                        return false;
                    default:
                        return true;
                }
            }
        }
    }
}
