# Rail Inspector

English · [한국어](README.ko.md)

Rail Inspector adds the **Rail Operations** panel to Cities: Skylines II. It inspects railway, subway, and tram tracks, helps repair track geometry, and manages rail vehicle performance and speed limits. The panel and diagnostic messages use Korean when the game is set to Korean and English for other game languages.

Install [Rail Inspector on Paradox Mods](https://mods.paradoxplaza.com/mods/170621/Windows).

## Use

- Open a city and select the track-and-magnifying-glass button near the top left. **Repair candidates** shows sharp curves, steep grades, abrupt grade changes, and elevation steps. **Operating notes** shows scheduled stops and estimates for speed limits due to track curvature. Tracks inside stations and other buildings are excluded from inspection and repair.
- Select a finding to focus the camera and see available actions. Paired track findings have separate lane selectors. Preview repairs before applying them, or choose connected nodes to adjust the grade or curve slowdown over a larger section. Saved cities retain applied geometry changes. **Undo last repair** is available for the most recent geometry change in the current session.
- **Mainline crossover speed** reduces extra slowdown where a train, subway, or tram moves between parallel tracks. It uses the more restrictive curvature of the two main tracks and respects the game's track and vehicle speed limits. Use **Adjusted crossover map** to find affected lanes.
- **Rail vehicle performance** sets top speed and acceleration for the base-game trams or passenger trains. Braking can be changed separately. **Track speed limits by line** can raise low limits to match assigned vehicles on the selected route. Shared tracks affect other services that use them.

## Build and install

Use Windows, PowerShell 7, and an installed copy of Cities: Skylines II. Rail Inspector **1.9.3** was built and tested against game version **1.7.0f1**.

```powershell
./build.ps1
./verify.ps1
```

For a non-default game installation, pass `-GamePath 'D:\SteamLibrary\steamapps\common\Cities Skylines II'` to both commands. The verification script checks crossover geometry and speed caps, map filtering, vehicle settings, and compatibility with older settings. With Node.js, run `node ./verify-ui.mjs` after building to check language switching, filter state, and recovery from broken UI data.

Copy the generated `dist/RailInspector` folder to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods` and launch the game. To restore the game's track speed settings, turn off **Mainline crossover speed**, restore manual curve overrides, and select **Stop matching and restore** for affected lines before saving your city. Exit the game and remove the copied folder to uninstall.
