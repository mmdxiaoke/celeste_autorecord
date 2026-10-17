# CelesteAutoRecord 1.0.0

Automatically record successful Celeste segments with OBS, remove deaths and failed attempts, and combine them into one video when you finish. Supports collectibles, Save and Quit, and F6 teleport continuation. Video processing continues after exiting the game.

Choose **Mode A (default): match the respawn point**, or **Mode B: extend up to one second**. Both clean up originals after the final video passes verification. Telescope footage is removed by default; this can be disabled in advanced settings.

Requires Windows x64, Everest 1.5901.0 or newer, and OBS Studio with its WebSocket server enabled and game capture/audio configured.

Place the ZIP in `Mods` without extracting it. Configure OBS and the output folder in Mod Options.

- **Ctrl+O:** Start / stop automatic recording.
- **Ctrl+P:** Save a manual progress point for rooms without a respawn change or confirmed collectible.
- **Ctrl+F:** Press twice within 5 seconds to finish the current video.
- **F6:** Preserve footage and resume when returning to the same map.

Menus and collaboration lobbies are skipped by default. Shortcuts are configurable. Teleporting cannot recover skipped footage; these videos are marked partial.

**When using SpeedrunTool save/load states, do not advance to another room or checkpoint. Loading a state does not rewind the recording journal.**
