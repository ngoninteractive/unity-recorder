# N-GON Recorder

A small Unity Editor package that records the game in Play Mode, its picture and FMOD's sound, into one MP4. Start and
stop it with a key.

Unity's own Recorder cannot record FMOD's sound, and a screen recorder captures the Editor around the game. This
records only the Game view's picture and the game's own mix.

## Requirements

- Unity 6 (6000.0 or later), on Windows. macOS and Linux should work but are untested.
- FMOD for Unity 2.03 in the project (its `FMODUnity` assembly).
- ffmpeg. On Windows: `winget install Gyan.FFmpeg`. Any build with libx264 works; a gyan.dev full build has every
  encoder below.
- Optional: a GPU encoder. NVIDIA (NVENC) is used when present, then AMD (AMF) and Intel (Quick Sync); x264 on the CPU
  is the fallback.
- Optional: the Input System package, so the keys also work while the Game view has focus in Play Mode.

## Install

In `Packages/manifest.json`:

```json
"com.ngoninteractive.recorder": "https://github.com/ngoninteractive/unity-recorder.git"
```

Add `#v0.1.1` to the URL to pin a version.

## Use

1. Open **Window > N-GON Recorder**. The keys work only while this window is open (docked or floating; it does not
   need focus).
2. Enter Play Mode and press **F8** to start recording. Press **F9** to stop. The file is saved in the background.
   While it saves, the window shows the file's name and a progress bar, and so do Unity's status bar and Background
   Tasks window (**Window > General > Progress**); the Game view says *Recording saved* when the file is ready, or
   *Saving failed*, with the reason in the console.
3. Pausing the Editor pauses the recording: no picture, no sound and no time are recorded until you unpause.

The keys are shortcuts named `N-GON Recorder/Start Recording` and `N-GON Recorder/Stop Recording`, rebindable in
**Edit > Shortcuts**.

The window shows what the Recorder is doing, a Start or Stop button, the keys, the size that will be recorded, and the
last file saved. Two toggles there decide what Play does:

- **Start recording when Play starts** (off by default).
- **Stop recording when Play stops** (on by default). Turned off, leaving Play pauses the recording and the next Play
  continues it in the same file; Stop (the key or the window's button, also in Edit Mode) saves it.

Closing the window saves a running or paused recording.

From a script: `Ngon.Recorder.Recorder.StartRecording()`, `StopRecording()`, `State`, `IsRecording`, `LastSavedPath`,
and the `Saved` event.

## Settings

**Preferences > N-GON Recorder**, saved per project in `UserSettings/`:

| Setting | Default | |
| --- | --- | --- |
| Output folder | blank | Blank saves to `J:\Recordings\<Product Name>` (made if missing). Otherwise an absolute path, or one relative to the project folder. |
| Frames per second | 60 | |
| Encoder | Auto | Auto tries NVENC, AMF, Quick Sync, then x264. |
| Quality | 19 | Constant quality: lower is better and larger. |
| Audio bitrate | 256 kbps | AAC, stereo. |
| ffmpeg path | blank | Blank finds it: the WinGet install, then `PATH`. |

## Files

Recordings are saved in the output folder as `<Product Name> yyyy-MM-dd HH-mm-ss.mp4`, named by the time recording
started: H.264 (BT.709, limited range) and AAC stereo. By default the folder is `J:\Recordings\<Product Name>`, for
Rotoscape `J:\Recordings\Rotoscape`. When the output folder cannot be created (no J: drive on that machine), recordings
go to `<project>/Recordings` instead and the console says so once; add `/[Rr]ecordings/` to the project's `.gitignore`
for that case.

While recording, the parts are kept in `<output folder>/.parts/<name>/` and deleted once the file is saved. If the
Editor goes down mid-recording, the window offers to save the unfinished recording from those parts.

## How sync works

The picture is captured against the system clock: a frame is repeated when the game runs slower than the recording's
frame rate and skipped when it runs faster, so the video always has the length of the time recorded. The sound is
tapped from FMOD's final mix and, when the file is saved, each part's sound is fitted to its part's video length
(stretched by at most 0.2%, the audio device's clock against the system's), so picture and sound stay together to
the end.

## Notes

- The sound is taken just before the master bus's fader: the Game view's Mute Audio does not silence the recording,
  while the game's own volume options do.
- The recorded size is the Game view's render size when recording starts (rounded down to even numbers). If it
  changes during a recording, the picture is scaled into the first size.
- Console lines start with `[N-GON Recorder]`.

## License

MIT. See [LICENSE.md](LICENSE.md).