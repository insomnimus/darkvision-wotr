using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Kingmaker;                              // Game
using Kingmaker.Blueprints.Root;              // BlueprintRoot
using Kingmaker.Controllers.Clicks.Handlers;  // ClickMapObjectHandler, ClickGroundHandler
using Kingmaker.EntitySystem.Entities; // MapObjectEntityData
using Kingmaker.GameModes;             // GameModeType
using Kingmaker.PubSubSystem;          // EventBus, ILockpickUIHandler
using Kingmaker.UI.MapObjectOvertip;   // AreaTransitionController
using Kingmaker.UI.MVVM._VM.Lockpick;  // LockpickVM (lock tool-choice window)
using Kingmaker.UI.Selection;          // SelectionManagerPC
using Kingmaker.UnitLogic.Commands;    // AreaTransitionGroupCommand
using Kingmaker.View;                  // EntityViewBase, ObstacleAnalyzer
using Kingmaker.View.MapObjects;       // InteractionPart family, LocalMapMarkerPart, AreaTransitionPart
using UnityEngine;                     // Bounds, Collider, Mathf

namespace WrathAccess.Exploration
{
    /// <summary>
    /// An interactable map object. Its categories come from the interaction parts it carries (many-to-
    /// many — a thing that's both lootable and searchable is in Containers and Search Points); lock/trap
    /// parts are state, not categories. Map objects rarely have a real name, so we label by the local-
    /// map marker description if it has one, else by interaction type ("Door", "Container", …). An object
    /// with no relevant interactions reports no categories and is excluded by the scanner.
    /// </summary>
    internal sealed class ProxyMapObject : ProxyEntity
    {
        private readonly MapObjectEntityData _obj;

        public ProxyMapObject(MapObjectEntityData obj) : base(obj) { _obj = obj; }

        // Curated naming (ObjectNames — puzzle runes etc.), resolved once: the patterns allocate.
        private ObjectNames.Naming _naming;
        private bool _namingResolved;
        internal ObjectNames.Naming Naming
        {
            get
            {
                if (!_namingResolved) { _namingResolved = true; try { _naming = ObjectNames.Resolve(_obj.View?.name); } catch { } }
                return _naming;
            }
        }

        // Mirror the local map's own marker filter (LocalMapMarkerPart.IsVisible): a static object stays
        // listed once it's been revealed, even if it's currently back in fog — so we keep showing things
        // the player has seen, like the map does. Perception gates the hidden ones: IsPerceptionCheckPassed
        // is true by default but false for secret/trapped objects until their perception check passes, so
        // undiscovered ones don't leak. (This is why we don't use the base current-visibility filter.)
        public override bool IsVisible => _obj.IsInGame && _obj.IsRevealed && _obj.IsPerceptionCheckPassed;

        // The source prefab/GameObject name, normalized to a stable dedupe key for mod-authored descriptions.
        public override string AssetKey => EnvDescriptions.NormalizeAssetKey(_obj.View?.name);

        // Footprint = half the object's larger horizontal extent (an enclosing radius for our planar
        // cursor). Sourced from the COLLIDERS, not renderers: MapObjectView sets AutoUpdateRenderers=false,
        // so the view never caches its renderers and GetMaxBounds() returns a zero-size box — but the
        // colliders ARE cached (the clickable physical extent). Looked up live (objects can resize).
        public override float Footprint
        {
            get
            {
                var view = _obj.View;
                if (view == null) return 0f;
                var b = new Bounds(view.transform.position, Vector3.zero);
                bool any = false;
                foreach (var col in view.Colliders)
                {
                    if (col == null) continue;
                    b.Encapsulate(col.bounds);
                    any = true;
                }
                if (!any) b = view.GetMaxBounds(); // fallback (e.g. an object with only hide-renderers)
                float r = Mathf.Max(b.extents.x, b.extents.z);
                // FLOOR for zero-extent objects: area transitions (and some markers) carry NO
                // colliders at all, so their footprint collapsed to a POINT — the gliding cursor
                // could never land "on" an exit (tester repro: near impossible to reach one).
                // Exits get a walk-into-doorway pad; other interactables a modest disc.
                if (r < 0.05f)
                    r = _obj.Get<AreaTransitionPart>() != null ? 1.5f
                        : _obj.Get<InteractionPart>() != null ? 0.5f : r;
                return r;
            }
        }

        public override IEnumerable<string> Nodes
        {
            get
            {
                // The ANIMATED half of a lever/switch twin (a scripted AlwaysDisabled door part with
                // a co-located real mechanism): not browsable at all — the mechanism is the one
                // logical control and reads the flip state. Both halves listing separately gave
                // "two lever 2s" (tester repro).
                if (IsSwitchVisual()) return new string[0];

                var nodes = new HashSet<string>();
                var interactions = _obj.Interactions; // InteractionPart parts only
                for (int i = 0; i < interactions.Count; i++)
                {
                    var part = interactions[i];
                    // A one-way door (DisableOnOpen) disables its part once opened, but the doorway is
                    // still a navigation landmark — keep it a DOOR (open → the "open doors" subcategory).
                    // A disabled CLOSED door stays out (HiddenPart gating / scripts) so secret doors don't leak.
                    if (part is InteractionDoorPart dr)
                    {
                        // AlwaysDisabled = a SCRIPTED animation "door", never a player interaction:
                        // Owlcat builds levers/switches as twins — an invisible mechanism plus an
                        // animated visual whose door part's IsOpen IS the flipped state (DH basement
                        // puzzle repro: flipped levers listed as "open doors"). Puzzle-driven gates
                        // are authored the same way. Not a door; the mechanism twin reads the state.
                        if (dr.Settings != null && dr.Settings.AlwaysDisabled) continue;
                        // A LEVER built on the door machinery (Gray Garrison statue puzzle, door
                        // levers): the game shows it with the Action icon and its own overtip name
                        // ("Mechanism Lever"), never as a doorway. A mechanism, not a door.
                        if (IsLever(dr)) { if (part.Enabled) nodes.Add("mechanisms"); continue; }
                        if (part.Enabled || dr.IsOpen) nodes.Add(dr.IsOpen ? "doors.open" : "doors");
                        continue;
                    }
                    // A HiddenPart gates the object's OTHER interactions: while unrevealed it disables them
                    // (Enabled = false) and they only turn on once a skill check is passed. Skip disabled
                    // parts so a hidden chest reads as a search point, not a container, until it's opened.
                    if (!part.Enabled) continue;
                    switch (part)
                    {
                        // Unrevealed hidden object → a search point (a skill check to reveal). Once Opened
                        // the real parts are enabled and categorize themselves, so we add nothing here.
                        case HiddenPart h: if (!h.Opened) nodes.Add("searchpoints"); break;
                        case InteractionLootPart l: nodes.Add(LootNode(l)); break; // "containers.<subtype>"
                        case InteractionSkillCheckPart _: nodes.Add("searchpoints"); break;
                        // A discovered trap — only while ARMED (TrapActive flips off on disarm/trigger;
                        // the game's highlight and interaction gate on it the same way).
                        case DisableTrapInteractionPart t: if (t.Owner != null && t.Owner.TrapActive) nodes.Add("traps"); break;
                        default: nodes.Add("mechanisms"); break; // dialog, combine, button, device, bark
                    }
                }
                // Area transitions and restrictions are separate entity parts, not InteractionParts.
                if (_obj.Get<AreaTransitionPart>() != null) nodes.Add("exits");
                // No interactable role → plain scenery (a prop). Surfaced so it can be browsed; visibility
                // still gates whether it's listed.
                if (nodes.Count == 0) nodes.Add("scenery");
                return nodes;
            }
        }

        // The primary taxonomy node, by interactable role and STATE. Priority: exits > loot > doors >
        // traps > search points > mechanisms — with one state flip: an exit DOOR still closed is
        // primarily a door (interacting opens it); once open it's primarily the exit. An unfound
        // HiddenPart reads as a search point (there's something here, but you haven't searched it out);
        // plain scenery is the silent-by-default scenery node. Skips disabled parts, EXCEPT an opened
        // one-way door — that stays a door landmark, on the doors.open node (its own sound).
        public override string Primary
        {
            get
            {
                // The animated half of a lever/switch twin: no primary at all (not cycled, not
                // sounded) — the mechanism twin is the one logical control. Mirrors Nodes.
                if (IsSwitchVisual()) return null;

                InteractionLootPart loot = null;
                bool door = false, doorOpen = false, trap = false, hidden = false, skill = false, mechanism = false;
                var interactions = _obj.Interactions;
                for (int i = 0; i < interactions.Count; i++)
                {
                    var part = interactions[i];
                    if (part is InteractionDoorPart d)
                    {
                        // Scripted animation doors (AlwaysDisabled) never count — see Nodes.
                        if (d.Settings != null && d.Settings.AlwaysDisabled) continue;
                        // A lever on the door machinery is a mechanism — see Nodes.
                        if (IsLever(d)) { if (part.Enabled) mechanism = true; continue; }
                        // disabled-but-open = an opened one-way door, still a door landmark (see Categories)
                        if (part.Enabled || d.IsOpen) { door = true; doorOpen = d.IsOpen; }
                        continue;
                    }
                    if (!part.Enabled) continue;
                    switch (part)
                    {
                        case InteractionLootPart l: loot = l; break;
                        case DisableTrapInteractionPart t: trap = t.Owner != null && t.Owner.TrapActive; break;
                        case HiddenPart h: if (!h.Opened) hidden = true; break;
                        case InteractionSkillCheckPart _: skill = true; break;
                        default: mechanism = true; break;
                    }
                }

                bool exit = _obj.Get<AreaTransitionPart>() != null;
                if (exit && !(door && !doorOpen)) return ScanTaxonomy.Exits;
                if (loot != null) return LootNode(loot);
                if (door) return doorOpen ? ScanTaxonomy.DoorsOpen : ScanTaxonomy.Doors;
                if (trap) return ScanTaxonomy.Traps;
                if (hidden || skill) return ScanTaxonomy.SearchPoints;
                if (mechanism) return ScanTaxonomy.Mechanisms;
                return ScanTaxonomy.Scenery;
            }
        }

        private static string LootNode(InteractionLootPart loot)
        {
            switch (loot.Settings.LootContainerType) // Settings is public on InteractionPart<T>
            {
                case LootContainerType.Chest: return ScanTaxonomy.ContainersChest;
                case LootContainerType.Unit: return ScanTaxonomy.ContainersCorpse;
                case LootContainerType.Environment: return ScanTaxonomy.ContainersEnvironment;
                case LootContainerType.PlayerChest: return ScanTaxonomy.ContainersStash;
                case LootContainerType.OneSlot: return ScanTaxonomy.ContainersSingle;
                // DefaultLoot + anything new → the catch-all container NODE. (This used to return the
                // raw sound stem "loot-generic", which is not a taxonomy key — Resolve() found no such
                // node and every DefaultLoot container went SILENT in the sonar/cues.)
                default: return ScanTaxonomy.ContainersOther;
            }
        }

        // The object's real name (curated marker label, else the designer's prefab name), or null when it
        // has neither — the announcement then falls back to the TYPE word (NameAndType), and the Name
        // property below keeps its old desc→prefab→category→"object" behaviour for other consumers.
        private string RealName()
        {
            var curated = Naming;
            if (curated != null) return curated.Name; // mod-authored, for the player ("slot 1: yellow rune")
            var desc = _obj.Get<LocalMapMarkerPart>()?.GetDescription();
            if (!string.IsNullOrEmpty(desc)) return WithDestination(desc); // curated/localized marker label wins
            var prefab = CleanName(_obj.View?.name);
            return string.IsNullOrEmpty(prefab) ? null : WithDestination(prefab); // the designer's prefab name ("Bag", "Jug")
        }

        // An area transition says WHERE IT LEADS: the game's own exit tooltip is often just "Area
        // Exit" (every world-map exit in the Market Square), so append the destination the enter
        // point names - the world map, another area's name, or a named part of this area - unless
        // the tooltip already says it ("To the temple of Desna"). Same-area parts without a local
        // name (the houses) add nothing; their tooltip ("Into the house") already carries it.
        private string WithDestination(string name)
        {
            var ep = _obj.Get<AreaTransitionPart>()?.AreaEnterPoint;
            if (ep == null) return name;
            string dest = null;
            try
            {
                var area = ep.Area;
                var current = Game.Instance?.CurrentlyLoadedArea;
                if (area != null && area.IsGlobalMap) dest = Loc.T("exit.world_map");
                else if (area != null && area != current) dest = area.AreaName;
                else
                {
                    var part = ep.AreaPart;
                    var local = part != null && part != area ? part.AreaLocalName?.ToString() : null;
                    if (!string.IsNullOrWhiteSpace(local)) dest = local;
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(dest)) return name;
            dest = TextUtil.StripRichText(dest);
            if (name.IndexOf(dest, System.StringComparison.OrdinalIgnoreCase) >= 0) return name;
            return Loc.T("exit.name_to", new { name, dest });
        }

        // The object's type word: the singular of its first node's category ("Door", "Container", …).
        // A door-machinery lever with an authored overtip name speaks THAT (what the sighted overtip
        // shows — "Mechanism Lever"), so six statue levers don't all read as bare "object".
        private string TypeWord()
        {
            var lever = Lever();
            if (lever != null && lever.Settings.HasOverrideName)
            {
                string over = null;
                try { over = TextUtil.StripRichText(lever.Settings.overrideName); } catch { }
                if (!string.IsNullOrWhiteSpace(over)) return over;
            }
            foreach (var key in Nodes)
            {
                var node = ScanTaxonomy.Get(key);
                var catKey = node == null ? null : node.IsCategory ? node.Key : node.Parent?.Key;
                switch (catKey)
                {
                    case "doors": return Loc.T("scan.singular.door");
                    case "containers": return Loc.T("scan.singular.container");
                    case "exits": return Loc.T("scan.singular.exit");
                    case "searchpoints": return Loc.T("scan.singular.search_point");
                    case "traps": return Loc.T("scan.singular.trap");
                    default: return Loc.T("scan.singular.object"); // mechanisms / scenery / unknown
                }
            }
            return Loc.T("scan.singular.object");
        }

        internal string UnnumberedName => RealName() ?? TypeWord();

        private string NumberedName(string name)
        {
            if (_obj.Get<AreaTransitionPart>() == null) return name;
            int number = WorldModel.ExitNumber(_obj, name);
            return number > 0 ? Loc.T("exit.numbered_name", new { name, number }) : name;
        }

        public override string Name => NumberedName(UnnumberedName);

        // Turn the designer's GameObject/prefab name into a readable object name: "Loot_Bag_Big 2" → "Bag
        // Big", "Horgus_Dialogue" → "Horgus", "Go_To_Sull" → "Go To Sull". Owlcat names map-object prefabs
        // after the real thing, so this beats the bare category ("Container"). Strips Unity clone/instance
        // suffixes, a few known noise prefixes/suffixes, and splits underscores/camelCase. NOTE: this is
        // "what it is", not "what it looks like" — puzzles needing visual detail want real model
        // descriptions later (deferred, e.g. render + vision). Tuned to observed names; extend as needed.
        private static readonly string[] NoisePrefixes = { "Loot_" };
        // "_object" = the designers' interaction-twin convention (the invisible mechanism half of a
        // lever/switch pair, e.g. "Drezen_lever (2) object") — redundant with the spoken type word.
        private static readonly string[] NoiseSuffixes = { "_Dialogue", "_object", " object" };

        private static string CleanName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Replace("(Clone)", "").Trim();
            // Unity's duplicate suffix is SPACE-separated (" 2"). An UNDERSCORED trailing number is
            // the designer's own ("Rune_Torture_2_Yellow_1" = the puzzle's slot 1, "WeaponStand_3") —
            // stripping it made every slot rune read alike (Shield Maze torture-room repro).
            s = Regex.Replace(s, @" \d+$", "").Trim();
            foreach (var p in NoisePrefixes)
                if (s.StartsWith(p, System.StringComparison.OrdinalIgnoreCase)) { s = s.Substring(p.Length); break; }
            foreach (var sfx in NoiseSuffixes)
                if (s.EndsWith(sfx, System.StringComparison.OrdinalIgnoreCase)) { s = s.Substring(0, s.Length - sfx.Length); break; }
            s = s.Replace('_', ' ');
            s = Regex.Replace(s, @"(?<=[a-z0-9])(?=[A-Z])", " "); // split camelCase
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > 0 ? s : null;
        }

        // The role pieces a curated composite (Composites.cs) folds into one line.
        internal string TypeWordText() => TypeWord();
        internal string CheckTextText() => CheckText();
        internal List<string> StateWordList() => StateWords();

        // Announce-node = Primary (the leaf: doors / containers.corpse / …); object part-set.
        protected override IEnumerable<Announce.ScanAnnouncement> StateParts()
        {
            var name = RealName();
            var type = TypeWord();
            foreach (var p in NameAndType(NumberedName(name ?? type), name == null ? null : type)) yield return p;
            var check = CheckText();
            if (check != null) yield return new Announce.CheckPart(check);
            var states = StateWords();
            if (states.Count > 0) yield return new Announce.ObjectStatePart(states);
        }

        // The skill-check tag sighted players read off the overtip — mirrors EntityOvertipVM exactly:
        // an unresolved InteractionSkillCheckPart speaks the game's own check text (skill name + DC
        // unless the author set HideDC); a resolved once-only check speaks passed/failed; an ARMED
        // discovered trap speaks the disarm skill (Trickery), like the trap overtip. Brackets are the
        // overtip's visual framing — stripped for speech.
        private string CheckText()
        {
            var sc = _obj.Get<InteractionSkillCheckPart>();
            if (sc != null)
            {
                if (sc.AlreadyUsed && sc.Settings.OnlyCheckOnce)
                    return Loc.T(sc.CheckPassed ? "object.check_passed" : "object.check_failed");
                var t = Kingmaker.UI.Common.UIUtility.GetSkillCheckText(sc);
                return string.IsNullOrEmpty(t) ? null : t.Trim('[', ']');
            }
            var trap = _obj.Get<DisableTrapInteractionPart>();
            if (trap != null && trap.Owner != null && trap.Owner.TrapActive)
            {
                var entry = Kingmaker.Blueprints.Root.BlueprintRoot.Instance.LocalizedTexts.Stats.Entries
                    .FirstOrDefault(k => k.Stat == Kingmaker.EntitySystem.Stats.StatType.SkillThievery);
                if (entry != null) return entry.Text;
            }
            return null;
        }

        // open / restricted / trapped — the same flags the old Extra joined.
        private List<string> StateWords()
        {
            var bits = new List<string>();
            var doorPart = _obj.Get<InteractionDoorPart>();
            // Real doors announce "open"; a scripted animation door (AlwaysDisabled — a lever's
            // flip, a puzzle gate) doesn't — its state reads on the mechanism twin below.
            if (doorPart != null && doorPart.IsOpen
                && !(doorPart.Settings != null && doorPart.Settings.AlwaysDisabled) && !IsLever(doorPart))
                bits.Add(Loc.T("object.open"));
            // A door-machinery lever: "lit" when a light object sits on it (the Gray Garrison
            // statue puzzle unhides a glow per activated statue and hides them all on a wrong
            // combination — the sighted player's progress cue), else "flipped" off its own animated
            // state. Hidden lights leave the scene entirely, so there's no "unlit" to read; like a
            // door's "open", the rest state says nothing.
            if (doorPart != null && IsLever(doorPart) && doorPart.Enabled)
            {
                if (HasLitTwin()) bits.Add(Loc.T("object.lit"));
                else if (doorPart.IsOpen) bits.Add(Loc.T("object.flipped"));
            }
            var flipped = SwitchTwinState();
            if (flipped.HasValue) bits.Add(Loc.T(flipped.Value ? "object.flipped" : "object.unflipped"));
            if (_obj.Get<InteractionRestrictionPart>() != null) bits.Add(Loc.T("object.restricted"));
            var trapPart = _obj.Get<DisableTrapInteractionPart>();
            if (trapPart?.Owner != null && trapPart.Owner.TrapActive) bits.Add(Loc.T("object.trapped"));
            return bits;
        }

        // A lever built on the door machinery: an enabled-by-design door part the designers tagged
        // with the ACTION interaction icon (real doorways are UIType None). Levers that open doors
        // (Door1Lever) and puzzle switches (the statue "doors") are authored this way.
        private static bool IsLever(InteractionDoorPart d)
            => d != null && d.Settings != null && d.Settings.UIType == UIInteractionType.Action;

        private InteractionDoorPart Lever()
        {
            var d = _obj.Get<InteractionDoorPart>();
            return IsLever(d) ? d : null;
        }

        // Is a LIGHT SOURCE object sitting on this one (≤1.5m, in game, no interactions, carrying an
        // enabled Unity Light)? Scene-authored glow markers ("Golfrey Light") are their own map
        // objects, shown/hidden by script — their presence IS the visible state.
        private bool HasLitTwin()
        {
            var p = Position;
            foreach (var mo in Game.Instance.State.MapObjects)
            {
                if (mo == null || ReferenceEquals(mo, _obj) || !mo.IsInGame) continue;
                float dx = mo.Position.x - p.x, dz = mo.Position.z - p.z;
                if (dx * dx + dz * dz > 1.5f * 1.5f) continue;
                if (mo.Interactions.Count > 0) continue;
                var view = mo.View;
                if (view == null) continue;
                var lights = view.GetComponentsInChildren<Light>(false);
                for (int i = 0; i < lights.Length; i++)
                    if (lights[i] != null && lights[i].enabled) return true;
            }
            return false;
        }

        // How close a mechanism and its animated twin sit: the authored pairs are ~0.1 m apart. Kept
        // tight — at 1.5 m the Shield Maze's blue puzzle button (1.36 m from the scripted password
        // DOOR) read a phantom "unflipped" off the door's state (tester repro).
        private const float TwinRadius = 0.6f;

        // Is THIS object the animated half of a mechanism twin? (a scripted AlwaysDisabled door
        // part, with a real interactable mechanism co-located ≤1.5m — the pairs sit ~0.1m apart).
        private bool IsSwitchVisual()
        {
            var dr = _obj.Get<InteractionDoorPart>();
            if (dr == null || dr.Settings == null || !dr.Settings.AlwaysDisabled) return false;
            var p = Position;
            foreach (var mo in Game.Instance.State.MapObjects)
            {
                if (mo == null || ReferenceEquals(mo, _obj)) continue;
                float dx = mo.Position.x - p.x, dz = mo.Position.z - p.z;
                if (dx * dx + dz * dz > TwinRadius * TwinRadius) continue;
                var ints = mo.Interactions;
                for (int i = 0; i < ints.Count; i++)
                    if (ints[i].Enabled && !(ints[i] is InteractionDoorPart)
                        && !(ints[i] is InteractionLootPart)) return true;
            }
            return false;
        }

        // A lever/switch MECHANISM's flipped state, read LIVE off its co-located animated twin —
        // the nearest map object (≤1.5m; the pairs sit ~0.1m apart) carrying a scripted
        // (AlwaysDisabled) door part, whose IsOpen is the flip. Null when this object isn't an
        // interactable mechanism or no twin exists — then no state part is spoken.
        private bool? SwitchTwinState()
        {
            bool interactable = false;
            var ints = _obj.Interactions;
            for (int i = 0; i < ints.Count; i++)
                if (ints[i].Enabled && !(ints[i] is InteractionDoorPart)
                    && !(ints[i] is InteractionLootPart)) { interactable = true; break; }
            if (!interactable) return null;

            var p = Position;
            bool? state = null;
            float bestSq = TwinRadius * TwinRadius;
            foreach (var mo in Game.Instance.State.MapObjects)
            {
                if (mo == null || ReferenceEquals(mo, _obj)) continue;
                float dx = mo.Position.x - p.x, dz = mo.Position.z - p.z;
                float dsq = dx * dx + dz * dz;
                if (dsq > bestSq) continue;
                var twins = mo.Interactions;
                for (int i = 0; i < twins.Count; i++)
                {
                    var dr = twins[i] as InteractionDoorPart;
                    if (dr != null && dr.Settings != null && dr.Settings.AlwaysDisabled)
                    { state = dr.IsOpen; bestSq = dsq; break; }
                }
            }
            return state;
        }

        // Same as clicking the object: paths to it and runs its interaction. We pass the current
        // selection (the unit source the click uses); the interaction's SelectUnit picks the actor.
        // forceOvertipInteractions: true — overtip interactions are hover-triggered in mouse mode and
        // we have no hover.
        public override InteractOutcome Interact()
        {
            var view = _obj.View;
            if (view == null) return InteractOutcome.NotSupported;

            // Area transitions (area exits) aren't InteractionParts, so ClickMapObjectHandler can't act on
            // them — that's why they read "can't interact". Trigger them the way the overtip's click does.
            var transition = _obj.Get<AreaTransitionPart>();
            if (transition != null) return TriggerTransition(view, transition);

            var units = Game.Instance?.SelectionCharacter?.SelectedUnits;
            if (units == null || units.Count == 0) return InteractOutcome.NotSupported;

            // Locked objects: route through the game's lock check so its tool-choice window (skill / +5 /
            // +10 / destroy) opens — the branch ClickMapObjectHandler.OnClick runs ABOVE Interact, which our
            // direct call (kept for the forced-overtip behaviour) skipped. LockpickScreen makes it accessible.
            if (LockpickVM.NeedLockpick(view))
            {
                EventBus.RaiseEvent<ILockpickUIHandler>(h => h.HandleLockpickRequest(view, false));
                return InteractOutcome.Started;
            }
            if (CombatMode.InTurnBased) CombatMode.CancelPathReservation(); // clean slate before issuing
            bool started = ClickMapObjectHandler.Interact(view.gameObject, units, forceOvertipInteractions: true);
            if (started) CombatMode.NoteIssuedCommand(CombatMode.CurrentUnit);
            return started ? InteractOutcome.Started : InteractOutcome.NotSupported;
        }

        // Mirrors AreaTransitionController.StartAreaTransition: move the party to the exit in formation,
        // then run each unit's UnitAreaTransition (the group command loads the next area once they arrive).
        // Refusals carry their REASON: the sighted click just goes dead at these gates (the overtip is
        // greyed), but "nothing happened" is unexplained by ear.
        private static InteractOutcome TriggerTransition(EntityViewBase view, AreaTransitionPart transition)
        {
            var game = Game.Instance;
            if (game == null || game.CurrentMode == GameModeType.Dialog) return InteractOutcome.NotSupported;
            if (game.Player.IsInCombat)
            {
                Tts.Speak(Loc.T("exit.in_combat"), interrupt: true);
                return InteractOutcome.RefusedSpoken;
            }
            // CanNotMove refusals usually raise the game's own warning toast (the global-map exits'
            // encumbrance gate: "You cannot travel. Your inventory's weight is too great."), which
            // WarningReader speaks — report RefusedSpoken so no generic line cancels it. The rare
            // silent refusal (a party member captured) falls back to the generic message.
            int warnings = WarningReader.Count;
            if (AreaTransitionController.CanNotMove(transition))
                return WarningReader.Count != warnings ? InteractOutcome.RefusedSpoken : InteractOutcome.NotSupported;

            var position = view.transform.position;
            var party = game.Player.GetPartyCharactersForGroupCommand(position);
            if (party.Count == 0) return InteractOutcome.NotSupported;

            var groupCommand = new AreaTransitionGroupCommand(party, transition);
            (game.UI.SelectionManager as SelectionManagerPC)?.MultiSelect(party.Select(u => u.View), canAddToSelection: false);
            ClickGroundHandler.MoveSelectedUnitsToPoint(
                ObstacleAnalyzer.GetDeepNavmeshPoint(position, 1.5f),
                ClickGroundHandler.GetDefaultDirection(position),
                preview: false, showTargetMarker: true,
                BlueprintRoot.Instance.Formations.MinSpaceFactor, ignoreHold: true,
                (unit, s) => AreaTransitionController.RunUnitTransitionCommand(groupCommand, unit, s.Destination, s.SpeedLimit));
            return InteractOutcome.Started;
        }
    }
}
