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

Use route A to verify an opening, disappearance of cursor ground on the return to North, and room-exit refresh. Use route B to verify a closure in the same camera turn. This notification test covered Lower City.

## Fixed-layout experiment

The camera heading is an input to each island controller. `IslesController.TickCameraRotation` broadcasts a cardinal heading, and each `IsleStateControllerView` applies its own offset and inversion before setting its animator direction parameters. The game also consults combat and per-island occupancy locks. The controller's `SetState` method applies a named animator state directly, updates the navmesh cuts and active objects, and runs the normal state entry and exit actions. This makes it possible to choose each island's layout independently of the camera.

The following dev-server experiments used native A* paths. Distances are the remaining distances from the calculated endpoint to the requested point, except for Middle City, where the reported distance is the larger of the start and end offsets from their requested markers. Paths ending near an interaction marker were sampled from the graph without using the interaction or walking the party.

| District | Fixed yaw | Result |
| --- | --- | --- |
| Lower City | 90° | Changing only `SmallMovingHouse2` from `SecondState` to `FirstState` opened route A (5.16 m short to under 1 cm) while route B continued to reach its endpoint. Putting all seven cut-bearing houses in their cut-clearing states also kept both samples open. |
| Middle City | 109.7° | Set the four island and mainland controllers and `WesternIslandHouse` to `FirstState`, and `NorthernIslandHouse` to `SecondState`. Four more pairs of active transition markers had paths within 1 m of both markers, including Lava Fountain portal to Shamira's mansion (5.46 m to 0.91 m) and Third Island portal to the brothel (5.47 m to 0.67 m). Both previously reachable sampled pairs remained reachable. |
| Upper City | 0° | Forcing `VellexiaIsland` to `FirstState` with the other three island controllers already in `FirstState` brought the routes from the brothel to Vellexia's mansion and from the lower main portal to Vellexia's lower portal to within 0.54 m and 0.36 m. In `SecondState` those paths ended 34.89 m and 10.81 m short. The Succubus Mansion to Storyteller portal sample stayed within 0.71 m in both configurations. |

In Middle City a temporary Harmony prefix blocked `TryRunMovement` for the six tested controllers after setting their states and clearing their animator heading parameters. The six states and the 2,158 walkable Recast triangles held across all four camera headings with the game unpaused. All six marker pairs from the fixed-camera test stayed within 1 m. The patch was removed after the experiment.

Removing city navmesh cuts alone can create paths through scenery that the game still shows as closed. Middle City's joint Mainland and Western Island rig moves its pivot by 12.21 m between animation states, and a separate mainland rig moves mechanics and transitions by 6 m. In Upper City, changing Vellexia Island's native state moved the mansion entrance onto its walkable surface. Use the actual island states for a fixed layout.

Battlebliss has its own rotation controller with no navmesh cuts. At a fixed 90° yaw, entering its `FirstState` unlocked `AlushinyrraLowerCity_BattleblissAccessOn` and hid `BattleblisPOI`. Returning to `SecondState` locked the flag again. The test did not enter the arena. Middle and Upper City island state changes also run scripts. A production toggle needs to preserve these side effects and distinguish rotation-controlled routes from quest gates and native portals. The fixed layout has sampled coverage in all three districts. Full coverage across entry points, save/load, quest phases, and actual party movement remains unverified.

## Fixed layout in WrathAccess

WrathAccess applies the open states on district entry and module reload. It blocks the game method that translates facing into scenery movement and holds each route controller's animator at its selected state. Holding the pose matters because some Lower City animators drift back to the closed state even with every heading parameter cleared. Applying the states through Owlcat's controller preserves the scenery, navmesh, and associated state actions. The camera and ordinary exploration controls keep working at every heading.

The deployed module held all eight Lower City, six Middle City, and four Upper City route controllers in their open poses through camera turns. In Middle City, the normal move-to-cursor action walked a selected party member from the raised Lava Fountain portal to within 2 cm of the chosen navmesh destination at Shamira's mansion, at a constant 270° yaw.
