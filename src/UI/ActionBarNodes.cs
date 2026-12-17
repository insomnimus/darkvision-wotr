using System;
using System.Collections.Generic;
using Kingmaker.PubSubSystem;
using Kingmaker.UI.MVVM._VM.ActionBar;
using Kingmaker.UI.UnitSettings; // MechanicActionBarSlot + subtypes
using WrathAccess.Exploration;
using WrathAccess.UI.Graph;

namespace WrathAccess.UI
{
    /// <summary>
    /// Graph factory for action-bar slots (the selected unit's abilities / spells / activatable items /
    /// special actions). Everything is read LIVE from the slot's underlying
    /// <see cref="MechanicActionBarSlot"/>, never the ActionBarSlotVM's cached reactive properties: the
    /// game rapidly repopulates these slots as it swaps the selected character, so a cached read would
    /// lag. Toggle abilities (Fight Defensively, Power Attack, stances…) carry a LIVE on/off/targeting
    /// value part — the async settle/revert (e.g. Saddle Up) announces itself while focused; the
    /// enabled gate (<c>IsPossibleActive</c>, the same value the game greys the slot by) is live too.
    /// Activate branches via Targeting (self-cast / aim / toggle); Space drills into the game tooltip.
    /// </summary>
    internal static class ActionBarNodes
    {
        public static NodeVtable Slot(ActionBarVM bar, ActionBarSlotVM vm)
        {
            Func<MechanicActionBarSlot> slot = () => vm?.MechanicActionBarSlot;
            Func<bool> enabled = () => slot()?.IsPossibleActive() ?? false;
            return new NodeVtable
            {
                ControlType = ControlTypes.Button,
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(() => slot()?.GetTitle() ?? ""),
                    // Toggle state (on / off / targeting) — LIVE, so the game's async settle under
                    // focus announces itself. Null (silent) for non-toggle slots.
                    new NodeAnnouncement(() =>
                    {
                        var s = slot();
                        if (AbilityTargeting.IsFuryPicker(s))
                        {
                            var weapon = AbilityTargeting.ConversionSlots(s).Find(w => w.IsActive());
                            return weapon == null ? Loc.T("value.off")
                                : Loc.T("actionbar.toggled", new { name = weapon.GetTitle(), state = Loc.T("value.on") });
                        }
                        var key = ToggleStateKey(s);
                        return key != null ? Loc.T(key) : null;
                    }, live: true, kind: AnnouncementKinds.Value),
                    // Resource count for non-toggles (uses / casts / charges) — read at focus time.
                    new NodeAnnouncement(() => ResourceText(slot()), kind: AnnouncementKinds.Value),
                    // The auto-use marker (the sighted slot's corner icon): this ability is the unit's
                    // DEFAULT ATTACK — left-clicking/interacting with an enemy casts it instead of
                    // swinging the weapon. Toggled by Backspace (the sighted right-click).
                    new NodeAnnouncement(() => IsDefaultAttack(slot()) ? Loc.T("actionbar.auto_use") : null,
                        kind: AnnouncementKinds.Selected),
                    GraphNodes.DisabledPart(enabled), // live (mounted Charge becoming usable announces)
                },
                SearchText = () => slot()?.GetTitle() ?? "",
                OnActivate = () => Activate(vm),
                OnSecondary = () => OpenSlotMenu(bar, vm),
                OnDrag = () => ActionBarDrag.OnSlot(vm), // Backslash: pick up / place (the mouse drag)
                OnDelete = () => ActionBarDrag.ClearSlot(vm), // Delete: the mouse "drop it off the bar"
                OnTooltip = () =>
                {
                    var s = slot();
                    if (AbilityTargeting.IsKineticBlastContainer(s))
                    {
                        var conversions = AbilityTargeting.ConversionSlots(s);
                        if (AbilityTargeting.IsSingleTargetedBlast(s, conversions)) s = conversions[0];
                    }
                    AbilityTargeting.OpenSlotTooltip(s);
                },
            };
        }

        /// <summary>The drop target the HUD lists while a drag is held: the first empty bar slot, so
        /// a picked-up spell/ability/item has somewhere to land besides an occupied slot (swap).</summary>
        public static NodeVtable EmptySlot(int index)
        {
            return new NodeVtable
            {
                ControlType = ControlTypes.Button,
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(() => Loc.T("actionbar.empty_slot", new { slot = ActionBarDrag.SlotName(index) })),
                },
                SearchText = () => Loc.T("actionbar.empty_slot", new { slot = ActionBarDrag.SlotName(index) }),
                OnActivate = () => Tts.Speak(Loc.T("actionbar.slot_empty"), interrupt: true),
                OnDrag = () => ActionBarDrag.OnEmpty(index),
            };
        }

        // The live "ui" value key for a toggle ability's state, or null if this slot isn't a toggle:
        //   on + waiting for a target -> "value.targeting"  (e.g. Saddle Up: on, but needs a mount target)
        //   on, no targeting          -> "value.on"          (a plain toggle, e.g. Fight Defensively)
        //   off                       -> "value.off"
        internal static string ToggleStateKey(MechanicActionBarSlot s)
        {
            if (!(s is MechanicActionBarSlotActivableAbility act) || act.ActivatableAbility == null) return null;
            var a = act.ActivatableAbility;
            if (!a.IsOn) return "value.off";
            return a.IsWaitingForTarget ? "value.targeting" : "value.on";
        }

        // The resource count labeled by the slot's kind ("3 casts", "1 charge"), a bare number for
        // unknown kinds, null for toggles (their state part reads instead) and slots with no resource.
        private static string ResourceText(MechanicActionBarSlot s)
        {
            if (s == null || ToggleStateKey(s) != null) return null;
            int res = s.GetResource();
            if (res <= 0) return null;
            var unitBase = ResourceUnitBase(s);
            return unitBase != null
                ? Loc.T("value.amount", new { count = res, unit = Loc.T("unit." + unitBase + (res == 1 ? "" : "s")) })
                : res.ToString();
        }

        // The resource-count's unit, by slot kind (singular base; caller adds "s" for plural). Null =
        // bare number (unknown kind). Spell family is the MechanicActionBarSlotSpell base + global magic.
        private static string ResourceUnitBase(MechanicActionBarSlot s)
        {
            if (s is MechanicActionBarSlotSpell || s is MechanicActionBarSlotGlobalMagicSpell) return "cast";
            if (s is MechanicActionBarSlotItem) return "charge";
            if (s is MechanicActionBarSlotAbility) return "use";
            return null;
        }

        private static bool IsDefaultAttack(MechanicActionBarSlot s)
        {
            return IsAutoUseSelected(s) || (s?.Unit?.Brain?.AutoUseAbility != null
                && AbilityTargeting.IsKineticBlastContainer(s)
                && AbilityTargeting.ConversionSlots(s).Exists(IsAutoUseSelected));
        }

        // IsAutoUse reports eligibility as well as selection. The brain holds the actual choice.
        private static bool IsAutoUseSelected(MechanicActionBarSlot s)
        {
            var ability = s is MechanicActionBarSlotSpontaneusConvertedSpell converted
                ? converted.Spell : AbilityTargeting.AbilityOf(s);
            return ability != null && (s?.Unit?.Brain?.IsAutoUseAbility(ability) ?? false);
        }

        // Backspace = the slot's MENU: everything the sighted slot offers beyond its main click, in one
        // list. First the convert flyout's entries (the little arrow on the slot — variants, a cleric's
        // spontaneous Cure spells, toggle sets), reachable here whether or not the slot is castable
        // (the main click only opens the flyout once the slot is spent); then set/clear default
        // attack when available and add to hotbar for slots the game can persist.
        private static void OpenSlotMenu(ActionBarVM bar, ActionBarSlotVM vm)
        {
            var s = vm?.MechanicActionBarSlot;
            if (s == null) return;
            var subs = AbilityTargeting.ConversionSlots(s);
            var unit = bar.SelectedUnit.Value;
            bool SourceStillSelected() => bar.SelectedUnit.Value == unit && ReferenceEquals(vm.MechanicActionBarSlot, s);
            var options = new List<(string Label, Action Select, Action Tooltip)>();
            if (!AbilityTargeting.IsSingleTargetedBlast(s, subs))
            {
                foreach (var sub in subs)
                    options.Add((sub.GetTitle(), () => AbilityTargeting.PickConversion(sub),
                        () => AbilityTargeting.OpenSlotTooltip(sub)));
            }

            var autoUseSlots = AbilityTargeting.IsKineticBlastContainer(s)
                ? subs.FindAll(CanAutoUse) : new List<MechanicActionBarSlot>();
            if (autoUseSlots.Count == 0 && CanAutoUse(s)) autoUseSlots.Add(s);

            void ToggleSelectedSlot(MechanicActionBarSlot target)
            {
                if (SourceStillSelected()) ToggleAutoUse(target);
                else Tts.Speak(Loc.T("actionbar.auto_use_refused"), interrupt: true);
            }
            void ExplainDefaultAttack() => Tts.Speak(Loc.T("actionbar.default_attack_help"), interrupt: true);

            var current = autoUseSlots.Find(IsAutoUseSelected);
            if (current != null)
            {
                options.Add((Loc.T("actionbar.clear_default_attack"), () => ToggleSelectedSlot(current), ExplainDefaultAttack));
                autoUseSlots.Remove(current);
            }
            if (autoUseSlots.Count > 0)
            {
                var label = Loc.T("actionbar.set_default_attack");
                options.Add((label, () =>
                {
                    if (autoUseSlots.Count == 1)
                        ToggleSelectedSlot(autoUseSlots[0]);
                    else
                        Screens.ChoiceSubmenuScreen.Open(label, autoUseSlots.ConvertAll(x => x.GetTitle()), -1,
                            i => ToggleSelectedSlot(autoUseSlots[i]), i => AbilityTargeting.OpenSlotTooltip(autoUseSlots[i]),
                            parent: Screens.ScreenManager.Current?.ParentScreen);
                }, ExplainDefaultAttack));
            }
            if (unit != null && bar.Slots.Count > 0 && !vm.IsRuntimeOnly.Value)
            {
                options.Add((Loc.T("actionbar.add_to_hotbar"), () =>
                {
                    if (SourceStillSelected()) OpenHotbarMenu(bar, vm);
                    else Tts.Speak(Loc.T("actionbar.cant_assign_slot"), interrupt: true);
                }, null));
            }
            if (options.Count == 0) { Tts.Speak(Loc.T("actionbar.no_options"), interrupt: true); return; }
            Screens.ChoiceSubmenuScreen.Open(s.GetTitle(), options.ConvertAll(o => o.Label), -1,
                i => options[i].Select(), i => options[i].Tooltip?.Invoke());
        }

        private static bool CanAutoUse(MechanicActionBarSlot slot)
        {
            try { return slot.IsAutoUse; }
            catch { return false; }
        }

        private static void OpenHotbarMenu(ActionBarVM bar, ActionBarSlotVM source)
        {
            var unit = bar.SelectedUnit.Value;
            var slot = source.MechanicActionBarSlot;
            var labels = new List<string>(bar.Slots.Count);
            foreach (var target in bar.Slots)
            {
                var entry = target.MechanicActionBarSlot;
                int number = target.Index + 1;
                labels.Add(entry == null || entry is MechanicActionBarSlotEmpty
                    ? Loc.T("actionbar.hotbar_slot_empty", new { slot = number })
                    : Loc.T("actionbar.hotbar_slot_occupied", new { name = entry.GetTitle(), slot = number }));
            }

            Screens.ChoiceSubmenuScreen.Open(Loc.T("actionbar.add_to_hotbar"), labels, -1, index =>
            {
                if (bar.SelectedUnit.Value != unit || !ReferenceEquals(source.MechanicActionBarSlot, slot)
                    || index >= bar.Slots.Count)
                {
                    Tts.Speak(Loc.T("actionbar.cant_assign_slot"), interrupt: true);
                    return;
                }

                int targetIndex = bar.Slots[index].Index;
                string name = slot.GetTitle();
                if (source.Index != targetIndex)
                {
                    unit.UISettings.SetSlot(slot, targetIndex);
                    EventBus.RaiseEvent<ISlotWasAddedHandler>(h => h.SlotWasAdded(unit));
                }
                Tts.Speak(Loc.T("actionbar.assigned_slot", new { name, slot = targetIndex + 1 }), interrupt: true);
            }, parent: Screens.ScreenManager.Current?.ParentScreen, searchByNumber: true);
        }

        // The sighted plain right-click (ActionBarSlotPCView.OnRightClick → OnSupportClick →
        // MechanicActionBarSlot.OnAutoUseToggle): set/clear this ability as the unit's default
        // attack. The slot subclasses gate on IsSuitableForAutoUse and silently no-op otherwise —
        // detect via the BRAIN state and speak the result either way (a dead entry would read as
        // broken).
        private static void ToggleAutoUse(MechanicActionBarSlot s)
        {
            bool was = IsAutoUseSelected(s);
            s.OnAutoUseToggle();
            bool now = IsAutoUseSelected(s);
            if (now == was)
            {
                Tts.Speak(Loc.T("actionbar.auto_use_refused"), interrupt: true);
                return;
            }
            Tts.Speak(Loc.T(now ? "actionbar.auto_use_set" : "actionbar.auto_use_cleared",
                new { name = s.GetTitle() }), interrupt: true);
        }

        internal static void Activate(ActionBarSlotVM vm)
        {
            var s = vm?.MechanicActionBarSlot;
            // A click does nothing useful when the slot can neither be activated nor (for a toggle)
            // deactivated — mirrors the game's own gate.
            bool blocked = s != null && !s.IsPossibleActive()
                && !(s is MechanicActionBarSlotActivableAbility act && act.IsPossibleDeactivate());
            int warnings = WarningReader.Count;
            Exploration.Targeting.Activate(vm); // branches: self-cast / aim / toggle

            // The game raises a warning only for some refusals (e.g. turn-based "not enough actions");
            // for a plainly-disabled ability it just plays a sound and reports no text. Give a spoken
            // fallback when it stayed silent, so Enter on a greyed slot always says something.
            if (blocked && WarningReader.Count == warnings)
                Tts.Speak(Loc.T("action.cant_use"), interrupt: true);
        }
    }
}
