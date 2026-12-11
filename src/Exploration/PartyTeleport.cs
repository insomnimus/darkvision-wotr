using System.Linq;
using Kingmaker;
using WrathAccess.Screens;

namespace WrathAccess.Exploration
{
    internal static class PartyTeleport
    {
        public static void ToCursor()
        {
            if (!Cheats.Enabled
                || !ControlState.HasControl || ScreenManager.Current?.Key != "ctx.ingame") return;

            var game = Game.Instance;
            var party = game.Player.PartyAndPets;
            var selected = game.SelectionCharacter.SelectedUnits
                .Where(unit => unit != null && party.Contains(unit)).ToArray();
            if (selected.Length == 0) { Tts.Speak(Loc.T("cheats.no_selected_party")); return; }

            var cursor = Cursor.Position;
            if (!cursor.HasValue) { Tts.Speak(Loc.T("scan.no_cursor")); return; }
            var point = cursor.Value;
            var destination = NavmeshProbe.Sample(point.x, point.z, point.y);
            if (!destination.OnNavmesh) { Tts.Speak(Loc.T("scan.not_walkable")); return; }

            // Same movement sequence as Toy Box's TeleportWrath.TeleportUnit.
            foreach (var unit in selected)
            {
                if (unit.View) unit.View.StopMoving();
                unit.Stop();
                unit.Position = destination.Point;
                foreach (var familiar in unit.Familiars)
                    if (familiar) familiar.TeleportToMaster(false);
            }
            Tts.Speak(Loc.T("cheats.teleported_selected_party"));
        }
    }
}
