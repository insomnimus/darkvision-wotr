# Alushinyrra navigation findings

Live Lower City test, 9 December 2026. Owlcat’s native navmesh and WrathAccess’s area cursor already respond to the moving city. The scanner’s existing room-map refresh eventually catches the changes, but can publish an intermediate layout and lag behind a newly walkable route. The implementation can stay in the hot-reloadable module.

## Reproducible routes

Tested through the dev server with the party stationary in `AlushinyrraLowerCity`. Directions come from the game’s `ICameraRotationStateHandler`. Lower City reported North, West, South, and East at rig yaws 270°, 0°, 90°, and 180° respectively.

| Route | Start and destination in world coordinates | North | West | South | East |
| --- | --- | --- | --- | --- | --- |
| A | `(-3.733, 54.325, -41.967)` to `(1.600, 54.002, -42.067)` | 5.13 m short | Reaches | 5.13 m short | 5.13 m short |
| B | `(3.633, 39.999, -54.433)` to `(14.700, 47.050, -49.433)` | Reaches | 12.98 m short | Reaches | 12.98 m short |

These are native `ABPath` results on the Recast graph. A partial route can return with `error == false`, so compare its endpoint to the intended destination. Returning to North restored all 2,971 original walkable triangle keys and the sampled route results. Numeric connected-component IDs changed across the round trip, so treat them as current-graph data.

From route A’s start, the mod’s `AreaSpace.Trace` reached `(-2.867, 54.345, -42.033)` facing West. Facing North, it stopped 0.64 m short and `NavmeshProbe.Sample` marked the destination off-mesh. The full route A still required a turn in its path. A straight cursor trace can stop even when the party can walk around to the destination.

## Update order

- Turning the camera while paused changed the rig yaw immediately. The city direction and graph stayed at North until unpause. Pausing mid-animation held four cut-bearing controllers in transition for the duration of the pause. Resuming emitted West again with the same camera yaw, so announcement logic should deduplicate that direction.
- The game raises `ICameraRotationStateHandler.StateChange`, then per-object `IIsleStateExitHandler` and `IIsleStateEnterHandler` events. Lower City had seven active controllers with navmesh cuts. In the measured North-to-West run, the first graph update came roughly 0.03 seconds after unpause, while one controller was still transitioning when route A became walkable. In the East-to-North run the last scenery transition took about six seconds.
- `GraphModifier.OnGraphsPostUpdate` fired for the tile updates, including the batch that opened route A. `AstarPath.OnGraphsUpdated` delivered zero callbacks during the sweep. Some scenery state entries produced no graph callback.
- During the interrupted North-to-West run, `RoomMap` rebuilt once while the city was paused mid-transition. After route A became walkable, it took about 2.5 seconds for the room map to publish the exits for the two endpoint rooms. The settled room map had an exit beside the tested opening, so its existing exit builder handled this crossing.

## Implementation handoff

Use the game’s direction event for the announced facing and the scenery and graph events for navigation refresh. Use the cut-bearing controllers’ transition state and pending graph work to recognize when a batch settles. A direction event or the first graph callback can arrive earlier. A paused or locked controller needs to be allowed to finish when the game resumes.

Schedule the room-map rebuild from the module tick and refresh the frontier and synthetic exit data from the same layout. Revalidate the world cursor’s ground after the refresh. If the point is still on the mesh, preserve it and let the existing reachability logic report a closed route. If its surface disappeared, give a localized cue and move the cursor to a predictable valid point. Continue using the live cursor trace and the game’s pathfinder.

Use route A to verify an opening, disappearance of cursor ground on the return to North, and room-exit refresh. Use route B to verify a closure in the same camera turn. Upper and Middle City and additional crossings remain untested.
