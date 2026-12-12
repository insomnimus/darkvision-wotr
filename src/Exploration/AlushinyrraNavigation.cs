using System;
using System.Collections.Generic;
using System.Reflection;
using Kingmaker;
using Kingmaker.Blueprints.Area;
using Kingmaker.Designers.EventConditionActionSystem.Events;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameModes;
using Kingmaker.PubSubSystem;
using Locations.Alushenyrra;
using Pathfinding;
using UnityEngine;
using WrathAccess.Screens;

namespace WrathAccess.Exploration
{
    internal sealed class AlushinyrraNavigation : GraphModifier, IIsleStateEnterHandler,
        IIsleStateExitHandler, IAreaHandler
    {
        private const float GraphQuietTime = 0.35f;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo HasCuts = typeof(IsleStateControllerView).GetField("m_HasNavmeshCuts", PrivateInstance);
        private static readonly FieldInfo IsleState = typeof(IsleStateControllerView).GetField("m_State", PrivateInstance);
        private static readonly object Transition = IsleState == null ? null : Enum.Parse(IsleState.FieldType, "Transition");
        private static AlushinyrraNavigation _instance;
        private readonly HashSet<IsleStateControllerView> _movingIsles = new HashSet<IsleStateControllerView>();
        private readonly HashSet<IsleStateControllerView> _initializedIsles = new HashSet<IsleStateControllerView>();
        private BlueprintAreaPart _part;
        private Vector3? _cursorAtChange;
        private bool _cursorHadGround;
        private bool _hasLayout;
        private bool _layoutPending;
        private bool _changing;
        private bool _waitingForRooms;
        private float _lastUpdate;

        internal static bool IsChanging => _instance != null && _instance._changing;
        internal bool DeferRoomBuild => _changing && !_waitingForRooms;

        protected override void OnEnable()
        {
            base.OnEnable();
            _instance = this;
            EventBus.Subscribe(this);
        }

        protected override void OnDisable()
        {
            EventBus.Unsubscribe(this);
            _instance = null;
            ResetArea();
            base.OnDisable();
        }

        public void OnAreaBeginUnloading() => ResetArea();
        public void OnAreaDidLoad() => ResetArea();

        internal static void OnIslandAttached(IsleStateControllerView isle)
        {
            if (_instance == null || !AlushinyrraLayout.HasLayout(Game.Instance?.CurrentlyLoadedArea?.name)) return;
            _instance._initializedIsles.Remove(isle);
            _instance._layoutPending = true;
        }

        internal void ResetArea()
        {
            AlushinyrraLayout.Release();
            _part = null;
            _hasLayout = false;
            _layoutPending = false;
            _changing = false;
            _waitingForRooms = false;
            _movingIsles.Clear();
            _initializedIsles.Clear();
        }

        private void SyncArea()
        {
            var part = AreaService.Instance?.CurrentAreaPart;
            if (part == _part) return;
            ResetArea();
            _part = part;
            _hasLayout = part != null && AlushinyrraLayout.HasLayout(Game.Instance?.CurrentlyLoadedArea?.name);
            _layoutPending = _hasLayout;
        }

        private void ApplyLayoutWhenReady()
        {
            if (!_hasLayout || AstarPath.active == null
                || LoadingProcess.Instance?.IsLoadingScreenActive == true) return;
            var game = Game.Instance;
            if (game.Player == null || (game.CurrentMode != GameModeType.Default
                && game.CurrentMode != GameModeType.Pause)) return;
            if (!_layoutPending && !AlushinyrraLayout.TowerLayoutChanged(_initializedIsles)) return;

            _layoutPending = false;
            try { AlushinyrraLayout.Apply(game, _initializedIsles); }
            catch (Exception e) { Main.Log?.Error("[city] applying fixed layout: " + e); }
        }

        public void OnStateEnter(IsleStateControllerView isle, string state) => IsleChanged(isle);
        public void OnStateExit(IsleStateControllerView isle, string state) => IsleChanged(isle);

        private void IsleChanged(IsleStateControllerView isle)
        {
            SyncArea();
            if (!Main.Enabled || !_hasLayout || isle == null || !Equals(HasCuts?.GetValue(isle), true)) return;
            _movingIsles.Add(isle);
            _lastUpdate = Time.unscaledTime;
            _waitingForRooms = false;
            if (_changing) return;

            _changing = true;
            _cursorAtChange = Cursor.WorldPosition;
            _cursorHadGround = HasGround(_cursorAtChange);
            FrontierModel.Invalidate();
            Scanner.InvalidateTopologyTargets();
        }

        public override void OnGraphsPostUpdate()
        {
            // Tile cuts reach this callback after A* has applied the work item and updated connectivity.
            if (!_changing) return;
            _lastUpdate = Time.unscaledTime;
            _waitingForRooms = false;
        }

        internal void Tick()
        {
            SyncArea();
            ApplyLayoutWhenReady();
            if (!_changing) return;

            var position = Cursor.WorldPosition;
            if (position != _cursorAtChange)
            {
                _cursorAtChange = position;
                _cursorHadGround = HasGround(position);
            }

            if (!_waitingForRooms)
            {
                if (!HasSettled()) return;
                RoomMap.InvalidateNow();
                _waitingForRooms = true;
                return;
            }

            if (!RoomMap.Ready) return;
            _waitingForRooms = false;
            _changing = false;
            _movingIsles.Clear();
            FrontierModel.Invalidate();
            var cue = "city.paths_changed";
            if (_cursorHadGround && !HasGround(position))
            {
                var game = Game.Instance;
                var unit = game.SelectionCharacter?.FirstSelectedUnit ?? game.Player?.MainCharacter.Value;
                Vector3? fallback = unit == null ? (Vector3?)null : Geo.Live(unit);
                if (HasGround(fallback))
                {
                    Cursor.Set(fallback.Value);
                    cue = "city.cursor_returned";
                }
                else
                {
                    Cursor.Clear();
                    cue = "city.cursor_cleared";
                }
            }
            if (CanSpeak) Tts.Speak(Loc.T(cue));
        }

        private bool HasSettled()
        {
            var astar = AstarPath.active;
            if (astar == null
                || astar.IsAnyGraphUpdateQueued || astar.IsAnyGraphUpdateInProgress || astar.IsAnyWorkItemInProgress
                || Time.unscaledTime - _lastUpdate < GraphQuietTime) return false;
            foreach (var isle in _movingIsles)
                if (isle != null && isle.isActiveAndEnabled && Transition != null
                    && Equals(IsleState.GetValue(isle), Transition)) return false;
            return true;
        }

        private static bool HasGround(Vector3? position)
        {
            if (!position.HasValue) return false;
            var p = position.Value;
            return NavmeshProbe.Sample(p.x, p.z, p.y).OnNavmesh;
        }

        private static bool CanSpeak => FocusMode.Active && ScreenManager.Current?.Key == "ctx.ingame";
    }
}
