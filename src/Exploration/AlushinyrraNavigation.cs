using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Kingmaker;
using Kingmaker.AreaLogic.AlushenyrraIsles;
using Kingmaker.Blueprints.Area;
using Kingmaker.Designers.EventConditionActionSystem.Events;
using Kingmaker.PubSubSystem;
using Locations.Alushenyrra;
using Pathfinding;
using UnityEngine;
using WrathAccess.Input;
using WrathAccess.Screens;

namespace WrathAccess.Exploration
{
    internal sealed class AlushinyrraNavigation : GraphModifier, ICameraRotationStateHandler,
        IIsleStateEnterHandler, IIsleStateExitHandler, IAreaHandler
    {
        private const float GraphQuietTime = 0.35f;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo HasCuts = typeof(IsleStateControllerView).GetField("m_HasNavmeshCuts", PrivateInstance);
        private static readonly FieldInfo IsleState = typeof(IsleStateControllerView).GetField("m_State", PrivateInstance);
        private static readonly object Transition = IsleState == null ? null : Enum.Parse(IsleState.FieldType, "Transition");
        private static readonly FieldInfo LastDirection = typeof(IslesController).GetField("m_LastDir", PrivateInstance);

        private static AlushinyrraNavigation _instance;
        private readonly HashSet<IsleStateControllerView> _movingIsles = new HashSet<IsleStateControllerView>();
        private BlueprintAreaPart _part;
        private CameraDirection? _direction;
        private Vector3? _cursorAtChange;
        private bool _cursorHadGround;
        private bool _inCity;
        private bool _changing;
        private bool _waitingForRooms;
        private bool _gaveCameraHint;
        private float _lastUpdate;
        private float _cameraHintAt;

        internal static bool IsChanging => _instance != null && _instance._changing;
        internal static bool InCity => _instance != null && _instance._inCity;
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
        public void OnAreaDidLoad() { }

        internal void ResetArea()
        {
            _part = null;
            _inCity = false;
            _direction = null;
            _changing = false;
            _waitingForRooms = false;
            _cameraHintAt = 0f;
            _movingIsles.Clear();
        }

        private void SyncArea()
        {
            var part = AreaService.Instance?.CurrentAreaPart;
            if (part == _part) return;
            ResetArea();
            _part = part;
            var game = Game.Instance;
            _inCity = part != null && game?.CurrentlyLoadedArea?.name?.StartsWith("Alushinyrra", StringComparison.Ordinal) == true;
            if (_inCity && game.IslesController != null)
                _direction = (CameraDirection?)LastDirection?.GetValue(game.IslesController);
        }

        public void StateChange(CameraDirection direction)
        {
            SyncArea();
            if (!Main.Enabled || !_inCity || direction == _direction) return;
            _direction = direction;
            _cameraHintAt = 0f;
            _gaveCameraHint = true;
            if (CanSpeak)
                Tts.Speak(Loc.T("city.facing", new { direction = DirectionWord(direction) }));
        }

        internal static void OnListenerTurn()
        {
            var city = _instance;
            if (city != null && city._inCity && !city._gaveCameraHint && !CameraFollowCursor.Active)
                city._cameraHintAt = Time.unscaledTime + 0.6f;
        }

        private void SpeakCameraHint()
        {
            if (_cameraHintAt <= 0f || Time.unscaledTime < _cameraHintAt || !CanSpeak) return;
            _cameraHintAt = 0f;
            _gaveCameraHint = true;
            var keys = InputManager.Actions
                .Where(action => action.Key == "camera.rotateLeft" || action.Key == "camera.rotateRight")
                .SelectMany(action => action.Bindings)
                .Select(binding => binding.DisplayName);
            var shortcuts = string.Join(", ", keys);
            Tts.Speak(string.IsNullOrEmpty(shortcuts)
                ? Loc.T("city.camera_hint_unbound")
                : Loc.T("city.camera_hint", new { shortcuts }));
        }

        private static string DirectionWord(CameraDirection direction)
        {
            switch (direction)
            {
                case CameraDirection.West: return Loc.T("geo.west");
                case CameraDirection.South: return Loc.T("geo.south");
                case CameraDirection.East: return Loc.T("geo.east");
                default: return Loc.T("geo.north");
            }
        }

        public void OnStateEnter(IsleStateControllerView isle, string state) => IsleChanged(isle);
        public void OnStateExit(IsleStateControllerView isle, string state) => IsleChanged(isle);

        private void IsleChanged(IsleStateControllerView isle)
        {
            SyncArea();
            if (!Main.Enabled || !_inCity || isle == null || !Equals(HasCuts?.GetValue(isle), true)) return;
            _movingIsles.Add(isle);
            _lastUpdate = Time.time;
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
            _lastUpdate = Time.time;
            _waitingForRooms = false;
        }

        internal void Tick()
        {
            SyncArea();
            SpeakCameraHint();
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
            var game = Game.Instance;
            var astar = AstarPath.active;
            if (game.IsPaused || game.IslesController.RotationLocked || astar == null
                || astar.IsAnyGraphUpdateQueued || astar.IsAnyGraphUpdateInProgress || astar.IsAnyWorkItemInProgress
                || Time.time - _lastUpdate < GraphQuietTime) return false;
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
