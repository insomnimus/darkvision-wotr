using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameModes;
using Kingmaker.Globalmap;
using Kingmaker.Globalmap.Blueprints;
using Kingmaker.Globalmap.State;
using Kingmaker.Globalmap.View;
using WrathAccess.Exploration;
using WrathAccess.Exploration.Overlays;
using WrathAccess.UI;
using WrathAccess.UI.Graph;
using Cursor = WrathAccess.Exploration.Overlays.Cursor;

namespace WrathAccess.Screens
{
    internal sealed class UnexploredNodesScreen : Screen
    {
        private sealed class Road
        {
            internal GlobalMapEdgeView Edge;
            internal GlobalMapPointView From, To;
            internal float Miles;

            internal string Describe() => Loc.T("worldmap.unexplored_road", new
            {
                distance = Geo.MilesStr(Miles),
                start = GlobalMapActions.Label(From, GlobalMapModel.TravelerPos),
                direction = ConnectedStep.RouteDirection(Edge, From, To, null),
                dest = ConnectedStep.ShortLabel(To),
            });
        }

        private readonly GlobalMapView _map;
        private readonly IGlobalMapTraveler _traveler;
        private readonly Road[] _roads;
        private Road _selected;

        private UnexploredNodesScreen(GlobalMapView map, IGlobalMapTraveler traveler)
        {
            _map = map;
            _traveler = traveler;
            _roads = Scan(map, traveler);
            Wrap = true;
        }

        private static bool AvailableOn(Screen parent) =>
            parent is GlobalMapScreen && GlobalMapModel.Active && Game.Instance.CurrentMode == GameModeType.GlobalMap
                && LoadingProcess.Instance?.IsLoadingScreenActive != true
            || parent is KingdomScreen && KingdomScreen.CampaignMapReady;

        internal static void Open()
        {
            var parent = ScreenManager.Current;
            var map = GlobalMapView.Instance;
            var traveler = Game.Instance?.GlobalMapController?.SelectedTraveler;
            if (AvailableOn(parent) && map?.State?.PathManager != null && traveler != null)
                parent.PushChild(new UnexploredNodesScreen(map, traveler));
        }

        private static Road[] Scan(GlobalMapView map, IGlobalMapTraveler traveler)
        {
            var paths = map.State.PathManager;
            var roads = new Dictionary<GlobalMapEdgeView, Road>();
            foreach (var from in map.Points)
            {
                if (from?.State?.IsRevealed != true || from.Edges == null) continue;
                float? approach = null;
                foreach (var edge in from.Edges)
                {
                    if (edge?.State?.Revealed != false || edge.IsLocked
                        || traveler is GlobalMapArmyState && edge.Blueprint.Type == GlobalMapEdgeType.PassableOnlyByPlayer
                        || GlobalMapPathManager.IsHiddenLocationInEdge(edge, from.Blueprint)) continue;
                    var to = edge.GetOppositeLocation(from);
                    if (to?.State == null) continue;

                    // Route only to the discovered end. The final leg is a directional move,
                    // so a normal location route to the far end may be impossible (or a detour).
                    if (!approach.HasValue)
                    {
                        if (traveler.Location == from.Blueprint) approach = 0f;
                        else
                        {
                            var route = paths.CalculateTravelerPathToLocation(traveler, from.Blueprint);
                            if (route == null || route.Path.Count == 0) break;
                            approach = paths.GetPathLength(route, false);
                        }
                    }
                    var miles = approach.Value + edge.Blueprint.Length;
                    if (traveler.Position.Edge == edge.Blueprint)
                    {
                        var fraction = traveler.Position.EdgePosition;
                        miles = edge.Blueprint.Length * (to == edge.Point1 ? fraction : 1f - fraction);
                    }
                    // Both ends can be discovered while the middle is still unexplored.
                    if (!roads.TryGetValue(edge, out var previous) || miles < previous.Miles)
                        roads[edge] = new Road { Edge = edge, From = from, To = to, Miles = miles };
                }
            }
            return roads.Values.OrderBy(r => r.Miles).ToArray();
        }

        public override string Key => "overlay.unexplored_nodes";
        public override string ScreenName => Loc.T("worldmap.unexplored_title");
        public override bool Exclusive => true;
        public override bool IsActive() => false;
        public override void OnUpdate()
        {
            if (!AvailableOn(ParentScreen) || GlobalMapView.Instance != _map
                || Game.Instance.GlobalMapController.SelectedTraveler != _traveler) Close();
        }

        public override void Build(GraphBuilder b)
        {
            b.BeginStop("roads").PushContext(ScreenName, "list");
            if (_roads.Length == 0)
                b.AddItem(ControlId.Structural("roads:empty"), GraphNodes.Text(() => Loc.T("worldmap.unexplored_empty")));
            for (int i = 0; i < _roads.Length; i++)
            {
                var road = _roads[i];
                b.AddItem(ControlId.ForObject(road.Edge), GraphNodes.Button(road.Describe,
                    () => { _selected = road; Close(); }, position: GraphNodes.Position(i + 1, _roads.Length)));
            }
            b.PopContext();
        }

        // Wait until the parent navigator is attached so arrows control the map again.
        internal static void PlaceCursorOnReturn()
        {
            if (!(ScreenManager.PreviousFocused is UnexploredNodesScreen list) || list._selected == null) return;
            var road = list._selected;
            list._selected = null;
            if (list._map != GlobalMapView.Instance || road.Edge == null || road.To == null) return;
            Navigation.Blur();
            ((GlobalMapSpace)Cursor.WorldMap.Space).LandOnRoad(road.To, road.Edge);
            Cursor.WorldMap.AnnounceCurrent();
        }

        private void Close() => ParentScreen?.RemoveChild(this);

        public override IEnumerable<ElementAction> GetActions()
        {
            yield return new ElementAction(ActionIds.Back, Message.Localized("ui", "action.close"), _ => Close());
        }
    }
}
