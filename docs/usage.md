# Usage

Record a performance with SteamVR, review and edit the take, then export it for animation in Blender or rendering in Unity. You can start with a headset and two controllers and add body trackers as needed.

## Record, review and export

1. **Record.** Start SteamVR, open the app and check that your devices appear. In Takes, click **Live** above the library to show the current device poses. Start recording with **Record** in the transport or **F9**, perform a short movement, then press again to stop. The recorder writes the take to disk as you move.
2. **Review.** Open the take from the library: the body is solved from the raw data and shown on your avatar. Scrub, trim with **I** and **O**, cut with **Del**. Change the calibration, the avatar or a setting, and the take solves again.
3. **Export.** Choose a folder and the formats: an FBX with your avatar, an armature-only FBX, Unity `.anim` clips. **Project Exports** selects the folder configured in Settings. [Export destinations](export-and-pipeline.md#where-exports-go)
4. **Open it in Blender or Unity.**

   - In Blender, open the exported FBX directly or use **Import VRMR Scene** with the [Blender add-on](../integrations/blender/README.md#install).
   - Export the take into a Unity project with the bridge installed. In Unity, run **Tools → VR Motion Bridge → Create Timeline From Scene**. [Unity bridge installation](../integrations/unity/com.vrmr.motion-bridge/README.md#install)

## Launch options

When starting the app with `dotnet run`, pass app options after `--`. For example, `dotnet run --project src/Vrmr.App -c Release -- --no-capture` starts the app with capture disabled.

- **`--data <folder>` or `--data=<folder>`** enables portable mode. Settings, calibrations, logs, takes, avatars and exports live under that folder. The app uses an isolated `Machine` subfolder for SteamVR, VRChat and registry lookups.
- **`--no-capture`** disables SteamVR, OSC, OSCQuery, log following and the global recording hotkey. You can still open, edit and export takes.
- **`--background`** opens the window without activating it.

The app rejects unrecognised arguments before opening its data.

### Viewport benchmarks

- On Windows, run `dotnet run --project src/Vrmr.App -c Release -- --bench <take.vrmr>` to check desktop redraws while paused and measure uncapped playback with the mesh, the skeleton only, and the mesh with 14 simulated devices. Capture sources stay off. Use a take whose avatar mesh the app can load.
- Use `--bench-live` in place of `--bench <take.vrmr>` to measure the real Live preview with SteamVR or VRChat input. With `--data`, the app uses that folder for its files and the real machine for source discovery.
- Use `--bench-seconds <seconds>` to change the sample duration per scenario from the default of 10 seconds. Playback and Live use the window's viewport size and render offscreen. FPS includes updating the preview, drawing, and waiting for GPU completion in batches. It excludes desktop composition and time between batches. The app writes results and allocations to its [log](troubleshooting.md) and exits.

Close any running instance that uses the same data folder before starting the benchmark.

## Recording

- The app records SteamVR device poses and tracking-state changes, plus finger motion through SteamVR Skeletal Input on supported controllers. It writes samples during recording and timestamps them on the same clock as any VRChat inputs.
- Start or stop recording with **Record** in the Live transport or the global hotkey (**F9** by default).
- The recording countdown selector beside **Record** offers 0, 1, 3 or 5 seconds; the same delay applies to the Record button and **F9**.
- **Split**, beside **Record** while recording, splits the take at that moment without stopping. When the recording stops, each stretch is a part of the take (see [Split a long take into parts](#split-a-long-take-into-parts)).

### Record sound

On Windows, the speaker button beside the countdown records sound with each take, such as the music you dance to. The menu next to it picks the sound:

- **An output device.** Everything the device plays, as you hear it. **Default output device** follows the Windows default.
- **A program.** Only that program's sound, such as a browser or music player. Other sounds and voice chat are left out. This needs Windows 11.

The slider sets the recording volume. While the menu is open, the meter above it shows the sound's live level after the volume, like OBS's mixer: each channel's magnitude solid, its peak lighter and its highest peak held for 2 s, green to -20 dB, yellow to -9 dB and red above. It shows why there is no level instead when the sound cannot be captured, for example when the program is closed. The sound is saved inside the take file, compressed with Opus to about 0.8 MB a minute. Stretches where nothing played are kept as silence, so the sound stays in step with the motion. A take where nothing played keeps no sound. Takes recorded by earlier versions keep their sound in a WAV file next to them; `vrmr compact` puts it inside the take. If the sound cannot be recorded, for example because the program is closed, the take records without it and a message says why.

In a take with sound, the **Audio** lane on the timeline shows its waveform, and the sound plays with the take. The speaker button in the transport mutes it. Other playback speeds play the sound faster or slower. Headsets play sound a little late, wireless ones by up to about 0.3 s. Use **Sound timing** in the Take inspector to delay the sound until the dance matches the beat.

The Audio lane draws the loudest samples faintly and the loudness solid, scaled so the loud passages fill the lane, and grows when the timeline is taller. Zoomed in to about 20 s across the timeline, it draws the sound's own samples, so the beats can be lined up exactly.

In the library a speaker icon marks a take with sound. **Split sound…** in the take's context menu saves a copy with only the motion, and the sound beside it as a WAV file of the same name, for example to share the motion without the sound. The app plays the two together; the take itself stays as it is.

### Optional VRChat inputs

- Enable OSC in **Action Menu → Options → OSC → Enabled** to capture face tracking, avatar parameters and camera poses. The app can start before or after VRChat. If VRChat was running first and another program uses port 9001, toggle OSC off and on so VRChat discovers the app through OSCQuery.
- For VRChat full-body tracking, calibrate in VRChat as usual. Use the avatar bool parameter `VRMR/Record` to start or stop a take from an avatar menu. [Calibration guide](calibration.md)
- In a world with Hyakuashi Udon Motion Recorder (HUMR), the app can record VRChat’s solved avatar motion from the log alongside the SteamVR poses. It can also follow the in-world recorder button.

## The live view

With SteamVR running, click **Live** above the take library to show what the devices do right now instead of a take: the headset, controllers and trackers with drop lines to the floor, each base station with its field of view, and the play area. Each device is drawn with its own SteamVR model, read from the SteamVR install, with its X, Y and Z axes on controllers and trackers; a take shows the models of the devices it recorded. A device that loses tracking stays at its last position, faded, as a simple shape. The device list shows each device's role, model, battery and tracking state. Click a take in the library to leave Live and review it; click **Live** again to return to the live view. Recording also switches to Live.

In Live, choose **Sync with VRChat** to use detected VRChat calibrations. The watcher status appears beside the last calibration age, and **Calibrate** is disabled. To capture the current SteamVR poses manually, choose a 1-, 3- or 5-second countdown and press **Calibrate**. [Calibration quick guide](calibration.md#quick-guide)

During take review, the timecode and frame number appear above the timeline. Use the timeline button in the transport area (**Ctrl+3**) to hide or show it, and drag its divider to resize it; reopening it restores its previous height. The library and inspector can also be hidden or shown (**Ctrl+1** and **Ctrl+2**).

## Guides in the 3D view

The **Guides** chip under the 3D view opens a list of guides drawn over the avatar in takes and in Live. They are hidden while recording.

- **Foot contact.** A ring under each foot in the limb colour, filled while the foot is planted and dashed while it is lifted. Contacts in a take are found as the Foot lock cleanup finds them: the sole within 4 cm of its ground level and slower than 0.3 m/s. A planted foot shows how far it has slid since touchdown from 1 cm, in amber from 2 cm. A foot more than 1 cm below the floor turns red and shows its depth.
- **Balance area.** The outline of the planted feet (the base of support): green while the centre of mass is over it, amber when not. Walking leaves it between steps; in a still stance, amber points at a pose a body could not hold.
- **Facing.** An arrow on the floor in the direction the hips face.
- **Motion path.** The hips' path on the floor: 2 s back, and in a take 2 s ahead (dashed), with a tick every half second and footprints at each contact.
- **View info.** The view's name, the frame with the take's frame rate (while playing, the rate the view plays at), the avatar's position, facing and ground speed, and the grid spacing, in the top-left corner. The grid's spacing follows the zoom.

The **L foot** and **R foot** lanes on the timeline show the same contacts for the whole take, in amber where the foot slid 2 cm or more.

The axis gizmo in the top-right corner turns with the camera; **Axis gizmo** in the Guides list hides it. Hovering it names the view a click picks. Click an axis to look from that side (+Z is the front of the avatar); click it again for the opposite side. Click the gizmo between the axes, or drag in the view, to go back to the perspective view. The camera always follows the avatar: panning moves the view beside it, and **F** or a double-click centres it again.

## Adjust a recorded take

The full-body IK solver uses the selected avatar’s skeleton and supports 3-point tracking (head and hands) through 11-point tracking. It can infer tracker roles and follow recorded VRChat calibrations, spine and measurement changes, and playspace resets. [Accuracy measurements](dev/accuracy.md#fewer-trackers-on-the-same-take)

Use the built-in mannequin or import a base model you own from its avatar package without opening Unity. The avatar library can merge face shapes from BlendShare add-ons. You can solve a recorded take again on another humanoid avatar. [Avatar guide](avatars.md)

Trim, cut and place a take with undo. These edits preserve the raw recording.

Because a take keeps the raw data, all of this can be changed after recording, and the take solves again in a fraction of a second:

- the calibration and every calibration setting (see [calibration.md](calibration.md));
- the avatar the take is solved onto (see [avatars.md](avatars.md));
- [tracker roles](calibration.md#assign-tracker-roles), which trackers are used, and a hand rotation correction;
- the body source (the IK solve, or VRChat's own IK where the take has it), the finger source, locomotion, VRChat's jumps, tracking-loss repairs and smoothing;
- the face and sound timing, and where the take is placed in the world.

Each loss is listed with its reason and shown on the timeline. A repaired tracker follows a nearby tracked body part through the gap and blends back to its recovered pose if tracking returns. Switch off a repair to keep the stretch as recorded, or mark a stretch as lost yourself. The marks are saved in the take. [Tracking loss and repair](dev/architecture.md#a-tracker-loses-tracking)

For a VRChat take, enable *Include VRChat jumps* to keep in-game jumps.

- **Follow VRChat's avatar scaling** is off by default: the avatar keeps its own size through the whole take. Switched on, the body follows VRChat's size; exports then carry the scale as keys on the armature's top node (FBX) or a scale curve on the avatar root (`.anim`).
- **Avatar scale** forces a fixed size. Zero means the avatar's own size.

### Split a long take into parts

A long session can be split into its dances with the part buttons in the timeline toolbar, between *Remove every trim and cut* and *Origin*. The parts are listed under the take in the library and on the timeline's **Parts** lane. Each part has its own name, notes, trims and settings, and solves and exports like a take. The take and its recording stay as they are: a part is an edit list saved in the take's file. Parts do not overlap.

A take is never split into one part. Without parts, the take is its own part and its trims are the part's start and end. When one part is left after a removal, the take gets that part's start, end and cuts, and the part goes.

- **Start** (**I**) and **End** (**O**) trim what is open to the playhead. In the whole take they move the take's trims and leave its parts as they are. Double-click a part on the **Parts** lane, or click it in the library, to open it; Start and End then move that part's start and end, never past its neighbours.
- **Split at pauses** finds the stretches where you stand or sit still and makes each stretch of motion between them a part. It reads the raw SteamVR devices, so moving with the thumbstick does not count. Splitting again replaces the parts. **Take → Parts → Pause detection** sets how long a pause lasts at least (3 s), the speed below which you count as still (12 cm/s, the mean of the headset, controllers at half weight, and trackers) and the shortest part (20 s). On a 33-minute dance session the defaults found 8 parts of 1.5 to 7 minutes. Two songs danced without a pause stay one part.
- **Split at playhead** splits the part under the playhead, or the take when it has no parts yet.
- **New part** makes the timeline selection (drag across the lanes) a part; parts it reaches into end before it or start after it, and a part it lies inside is split around it. With nothing selected, it makes a part of the gap between parts around the playhead: from the end of the part before it, or the take's start, to the start of the part after it, or the take's end. In a take without parts, put the playhead outside its trims: the take and the new part become two parts.
- New parts are named after the take with **Part 1**, **Part 2** and so on. Splitting a part you named gives the second piece the name with "(2)".
- **Delete part** deletes the part being worked on, **Remove all parts** all of them; the take keeps its recording and undo brings them back. **Remove part…** in a part's context menu removes one from the library.
- **Del** still leaves a selected range out of the take or open part, and right-clicking a cut on the timeline brings it back (takes from older versions may have cuts).
- Drag a part's start or end on the **Parts** lane. Click a part there to select it. A click elsewhere on the timeline moves the playhead and keeps the selection; drag across the lanes to select again, and press **Esc** to clear it.
- **Z** zooms the timeline to the selection (else the selected part, else the kept range) and **Shift+Z** shows the whole take; the two buttons at the right of the timeline's header do the same.
- With **Loop** on, playback stays in the part being worked on and starts it again at its end.

A badge over the Take tab and the timeline says what is open: **TAKE**, or **PART 3 OF 9** with a link to the whole take. In the library an accent bar marks the open take or the selected part, and the part under the playhead has an accent name; on the Parts lane the selected part is solid and the one under the playhead outlined. Double-click a take's or part's name in the library (or use Rename in its menu) to rename it. A renamed take's file, and its sound file, take its name when the take is saved; a rename in the library saves at once. Every part change is an undo step. The library follows the recordings folder by itself; the refresh button above it reads the folder again.

Thumbstick movement and VRChat's jumps are off for new takes. A stretch of more than 4 s in which VRChat reports the avatar off the ground is not taken for a jump: it ends where VRChat's vertical speed comes to rest.

Moving between a take and its parts keeps the recording in memory. A take is not solved again when nothing it is solved from changed: going back to a part, undoing a change or setting a value back reuses the earlier solve.

## Export options

- **Parts.** For a take split into parts, **Options → Parts** writes the open take, the current part (the selected one, else the one under the playhead), or every part to files of its own, named after the part.
- **FBX.** Export with the avatar’s meshes, textures and face shape keys, or export the armature on its own.
- **Blender.** Import avatar motion, face shapes, parameters and cameras with the add-on. It also supports retargeting and **Send to Unity**.
- **Unity.** Use transform `.anim` clips for Generic rigs or the Unity bridge for Humanoid setup, clip generation and Timeline import. Play the animation on your avatar to render with components such as hair and cloth physics.

The desktop exports takes. Multi-actor scene export is available through the scene engine only. [Scene exports](export-and-pipeline.md#scenes)

See the [export guide](export-and-pipeline.md) for format details and the Blender and Unity workflows.

## See also

- [calibration.md](calibration.md): VRChat-style calibration, its settings and the calibration library.
- [avatars.md](avatars.md): the avatar library and solving a take onto another avatar.
- [file-formats.md](dev/file-formats.md): what is inside a take and a scene file.
- [accuracy.md](dev/accuracy.md): how the solve was measured against VRChat, and the results.
