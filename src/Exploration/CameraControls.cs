using System;
using System.Reflection;
using Kingmaker;
using Kingmaker.Blueprints.Area;
using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.View;                   // CameraRig
using UnityEngine;

namespace WrathAccess.Exploration
{
    /// <summary>
    /// Camera pan / rotate / follow for low-vision players, replicating the game's own camera controls.
    /// Pan calls the <see cref="CameraRig"/>'s own keyboard scroll methods. Rotation steps between
    /// the area map's cardinal headings. Follow
    /// engages the game's <c>CameraController.Follower</c> on the selected character (the same follower the
    /// game releases when you scroll manually). Registered in the Exploration input category, so — exactly
    /// like the game — they work in an area while you have control and go dead in cutscenes, dialogue, menus,
    /// and on the world map (which has its own camera).
    /// </summary>
    internal static class CameraControls
    {
        private static CameraRig Rig => Game.Instance?.UI?.GetCameraRig();

        // The CameraRig's private keyboard scroll methods, resolved once.
        private static readonly MethodInfo PanUpM = Method("AddUp");
        private static readonly MethodInfo PanDownM = Method("AddDown");
        private static readonly MethodInfo PanLeftM = Method("AddLeft");
        private static readonly MethodInfo PanRightM = Method("AddRight");

        private static MethodInfo Method(string name)
            => typeof(CameraRig).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);

        // In follow-cursor mode, CameraFollowCursor polls the pan keys to adjust its saved offsets.
        public static void PanUp() { if (!CameraFollowCursor.Active) Invoke(PanUpM); }
        public static void PanDown() { if (!CameraFollowCursor.Active) Invoke(PanDownM); }
        public static void PanLeft() { if (!CameraFollowCursor.Active) Invoke(PanLeftM); }
        public static void PanRight() { if (!CameraFollowCursor.Active) Invoke(PanRightM); }

        public static void RotateLeft() => Rotate(-1);
        public static void RotateRight() => Rotate(1);

        private static void Rotate(int direction)
        {
            var rig = Rig;
            if (rig == null) return;
            float north = AreaService.Instance?.CurrentAreaPart?.LocalMapRotation
                ?? Game.Instance.CurrentlyLoadedArea?.LocalMapRotation ?? 0f;
            float quarter = Mathf.DeltaAngle(north, rig.transform.eulerAngles.y) / 90f;
            float nearest = Mathf.Round(quarter);
            // Unity can return a yaw just to either side of an exact heading.
            if (Mathf.Abs(quarter - nearest) < 0.0001f) quarter = nearest;
            float next = direction > 0 ? Mathf.Floor(quarter) + 1f : Mathf.Ceil(quarter) - 1f;
            float yaw = Mathf.Repeat(north + next * 90f, 360f);
            if (CameraFollowCursor.Active) CameraFollowCursor.SetAngleForYaw(yaw);
            rig.RotateToImmediately(yaw);
        }

        // Zoom nudges: with the follow-cursor camera on they adjust the PERSISTED preferred zoom
        // (the glue enforces + eases it); otherwise the game's own transient zoom (its speed, its
        // clamps). Announce the resulting percentage either way so the change is audible.
        public static void ZoomIn() { if (CameraFollowCursor.Active) CameraFollowCursor.NudgeZoom(1); else Zoom(zoomIn: true); }
        public static void ZoomOut() { if (CameraFollowCursor.Active) CameraFollowCursor.NudgeZoom(-1); else Zoom(zoomIn: false); }

        private static void Zoom(bool zoomIn)
        {
            var zoom = Rig?.CameraZoom;
            if (zoom == null) return;
            if (zoomIn) zoom.ZoomIn(); else zoom.ZoomOut();
            // CurrentNormalizePosition lags a frame (smoothed) — read the player target via the same
            // normalization the game uses so the spoken percent reflects the press just made.
            Tts.Speak(Loc.T("camera.zoom", new
            {
                percent = UnityEngine.Mathf.RoundToInt(UnityEngine.Mathf.Clamp01(TargetNormalizedZoom(zoom)) * 100f),
            }), interrupt: true);
        }

        private static readonly FieldInfo ZoomPlayerPosF =
            typeof(Kingmaker.View.CameraZoom).GetField("m_PlayerScrollPosition", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo ZoomLenF =
            typeof(Kingmaker.View.CameraZoom).GetField("m_ZoomLenght", BindingFlags.NonPublic | BindingFlags.Instance);

        private static float TargetNormalizedZoom(Kingmaker.View.CameraZoom zoom)
        {
            if (ZoomPlayerPosF == null || ZoomLenF == null) return zoom.CurrentNormalizePosition;
            float len = (float)ZoomLenF.GetValue(zoom);
            return len <= 0f ? 0f : (float)ZoomPlayerPosF.GetValue(zoom) / len;
        }

        private static void Invoke(MethodInfo m)
        {
            var rig = Rig;
            if (rig == null || m == null) return;
            try { m.Invoke(rig, null); }
            catch (Exception e) { Main.Log?.Error("[camera] " + e.Message); }
        }

        // Follow the selected character with the game's own camera follower (auto-released when you pan/rotate
        // or scroll manually — the rig calls Follower.Release() then). CameraController is a decompile-skipped
        // type, so reach the Follower reflectively off the live object.
        public static void Follow()
        {
            var unit = SelectedUnit();
            var cc = Game.Instance?.CameraController;
            if (unit == null || cc == null) return;
            try
            {
                var follower = cc.GetType().GetProperty("Follower")?.GetValue(cc)
                            ?? cc.GetType().GetField("Follower")?.GetValue(cc);
                follower?.GetType().GetMethod("Follow", new[] { typeof(UnitEntityData) })
                        ?.Invoke(follower, new object[] { unit });
            }
            catch (Exception e) { Main.Log?.Error("[camera follow] " + e.Message); }
        }

        // The character to follow: the current single selection (Ctrl+1..6), else the main character.
        private static UnitEntityData SelectedUnit()
        {
            var sel = Game.Instance?.SelectionCharacter?.SelectedUnits;
            if (sel != null)
                foreach (var u in sel)
                    if (u != null) return u;
            return Game.Instance?.Player?.MainCharacter.Value;
        }

        /// <summary>
        /// Read the game's HUD compass (the widget sighted players watch spin as the camera turns):
        /// the camera's facing as a direction word and as the widget's own needle angle — both in
        /// the MAP frame (the game's north; the widget's exact formula, IngameMenuVM.RotateCamera, is
        /// rig yaw minus the area's map rotation, reading 0 when the camera is reset). The VIEW
        /// direction is the rig yaw − 180 (the rig is mounted looking back — see MapFrame).
        /// </summary>
        public static void AnnounceCompass()
        {
            var rig = Rig;
            if (rig == null || Game.Instance?.CurrentlyLoadedArea == null) return;
            float yaw = rig.transform.eulerAngles.y - 180f; // screen-up in world terms
            float needle = MapFrame.ToMap(yaw);
            Tts.Speak(Loc.T("camera.compass", new
            {
                dir = Geo.DirectionWord(yaw),
                needle = UnityEngine.Mathf.RoundToInt(needle),
            }), interrupt: true);
        }
    }
}
