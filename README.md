# Rail Inspector

English · [한국어](README.ko.md)

Rail Inspector adds the **Rail Operations** panel to Cities: Skylines II. Use it to inspect and repair train and tram track geometry, adjust speed settings, and reduce curve slowdown on recognized train, subway, and tram crossovers. The panel and diagnostic messages use Korean when the game is set to Korean and English for other game languages.

Install [Rail Inspector on Paradox Mods](https://mods.paradoxplaza.com/mods/170621/Windows).

## Start a track inspection

1. Open a city and select the track-and-magnifying-glass button near the top left. Start in **Repair candidates** and switch between **Ordinary tracks** and **Merges and branches**. **Operating notes** shows scheduled passenger stops and estimates for speed limits due to track curvature.
2. Select a finding to move the camera to that location. If both lanes of a double-track section have the same issue in the same place, the list shows one row. Use the lane buttons in the detail panel to select the lane to inspect or edit.
3. Read the repair preview before applying it. When you edit the tracks yourself, use **Rescan** to refresh the findings. With the game's default selection tool, you can also select findings and numbered edit nodes directly on the map.

## Common use cases

### Smooth a steep bridge approach

Select the grade finding and check the blue dashed line in the preview. It shows which tracks will change. Choose **Smooth grade in this section** to use the automatic plan. To extend the approach, choose **Choose nodes to grade** and add connected nodes at either end with the **+** buttons. Check the expected grade and height changes, apply the repair, then give the simulation time to rebuild the lanes. On a street-running tram route, the repair can change the road elevation as well.

**Smooth grades across city** processes eligible grade findings across all filters and pages. **Repair tracks across city** also includes eligible elevation steps and sharp curves. **Stop remaining batch repairs** stops pending edits. **Undo last repair** can revert the latest edit or batch while the city is open, subject to the tracks still matching the repair.

### Check a slow crossover

**Mainline crossover speed** is enabled by default. On a recognized connection between parallel tracks, it uses the greater curvature of the two main tracks to reduce the extra slowdown on the connecting lane. **Adjusted crossover map** shows adjusted lanes in purple. Filter by train, subway, or tram, then use **Nearest**, **Previous**, or **Next** to inspect them. Station lanes, level crossings, and track inside buildings are excluded from this adjustment.

For a specific lane, the **curve factor** scales the curvature used by the game's speed calculation while keeping the track geometry. A 30% setting uses 30% of the original curvature. A 0% setting disables curve slowdown for that lane. Choose 100% to restore its original curvature. A manual curve factor takes precedence over crossover adjustment.

### Match a route to faster vehicles

Open **Rail vehicle performance** to set top speed and acceleration for the base-game trams or European and North American passenger trains. Turn on **Override braking** if you also want to change braking. Vehicle settings apply across cities.

Use **Track speed limits by line** to compare the reference top speed with the route's track limits. For a completed and active passenger train or tram line, **Match on dedicated tracks** raises lower limits on its confirmed route. For trams, **Also match on street tracks** includes lanes on roads. The fastest assigned consist supplies the reference speed when there are several. Other services using those tracks follow the adjusted limits. Street-running tram changes affect the tram track speed field, while cars keep their own lane speed limits.

## Inspection and repair scope

| Finding | What it measures |
| --- | --- |
| Steep grade | Maximum grade of at least 5% for train tracks or 8% for tram tracks. |
| Abrupt grade change | At least 5 percentage points of change between adjacent curve samples or across a connection. |
| Elevation step | At least 0.25 m between the endpoints of connected lanes that share a path node. |
| Sharp curve | Approximate horizontal radius of 80 m or less for train tracks or 22 m or less for tram tracks, or a junction angle of at least 25°. |
| Curve speed limit | A calculated limit at least 10% below the comparable straight track for a compatible vehicle. Vertical bends and curvature stored by the game are identified separately when possible. |
| Scheduled stop | A boarding point used by a scheduled passenger train or tram line. |

Tracks inside stations, depots, and other buildings are excluded from geometry inspection and repair. Automatic grade repairs keep both end elevations fixed and can adjust intermediate nodes or lane curves. The automatic planner tries up to 12 track sections, with a maximum elevation change of 12 m. A lane-only grade repair has a 0.5 m limit. Branches, fixed nodes, crossings, or intermediate connections can limit the available repairs. A lane elevation repair changes the path used by vehicles, so the visible trackbed or bridge can still show a step. A sharp curve that needs a different track layout remains a manual edit.

Speed estimates describe the limits calculated from the lane geometry, vehicle, and track speed. Braking for stations, signals, and the spacing to the vehicle ahead still affect actual running speed.

## Saves and removal

The city save records geometry edits, manual curve factors, the crossover setting, and line speed rules. Vehicle performance settings are kept separately in `ModsSettings/RailInspector` and apply to all cities. Keep a separate city save before large geometry edits if you may want to return to the original layout later. The in-session undo history ends when you leave the city.

To restore speed settings before removal, turn off **Mainline crossover speed**, restore manual curve overrides to 100%, and select **Stop matching and restore** on affected lines. Shared lanes can stay adjusted while another followed line still needs them. To clear vehicle overrides, use **Restore defaults** for each vehicle type. Save the city, then remove the mod from your playset or remove the manually installed folder after closing the game. Use your earlier save if you want to revert geometry that has already been saved.

## Troubleshooting

- A repair can wait for the game to rebuild the lanes. Resume the simulation, wait for the rebuild, and select **Rescan**.
- A slow vehicle may still be approaching a scheduled stop or following a signal or another vehicle. Compare the actual speed with the limit shown in **Operating notes**. A lane missing from the crossover map was not adjusted.
- If your speed line is not listed, check that it is a completed passenger train or tram route. Use **Refresh** after changing the route. When the game is still calculating part of the route, the panel can show confirmed lanes while the rule waits for a complete path.
- If a scan fails, check `Player.log` in the game's user data folder for the Rail Inspector exception. In a report, include the game and mod versions, the action or panel that failed, and the relevant log excerpt.

## Build and install

Use Windows, PowerShell 7, and an installed copy of Cities: Skylines II. Rail Inspector **1.9.3** was built and tested against game version **1.7.0f1**.

```powershell
./build.ps1
./verify.ps1
```

For a non-default game installation, pass `-GamePath 'D:\SteamLibrary\steamapps\common\Cities Skylines II'` to both commands. The verification script checks crossover geometry and speed caps, map filtering, vehicle settings, and compatibility with older settings. With Node.js, run `node ./verify-ui.mjs` after building to check language switching, filter state, and recovery from broken UI data.

Copy the generated `dist/RailInspector` folder to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods` and launch the game. Keep one active copy in the playset if you've also installed the Paradox Mods release.
