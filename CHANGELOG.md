# Changelog

## 0.1.1

- Saving shows its progress: a progress bar in the Recorder window with the file's name, and a task in Unity's status
  bar and Background Tasks window, both following ffmpeg as it writes the file and then while it finishes it. The Game
  view says *Recording saved* when the file is ready, or *Saving failed*.
- Short stops in FMOD's mixer, such as an Editor garbage collection, are filled with silence just after they happen, so the
  sound after them stays in time. Before, only stops longer than 250 ms were, and the rest was put right only when the
  part was saved.

## 0.1.0

- First version: records the Game view's picture in Play Mode and FMOD's mix into one MP4 with ffmpeg (NVENC, AMF,
  Quick Sync or x264, AAC stereo).
- F8 and F9 start and stop recording while the Recorder window is open; rebindable in Edit > Shortcuts.
- Editor pause pauses the recording. With "Stop recording when Play stops" off, a recording spans several Play
  sessions and is joined into one file.
- Unfinished recordings (the Editor went down mid-recording) can be saved from the window.
- Recordings go to `J:\Recordings\<Product Name>` by default, or to `<project>/Recordings` when that cannot be created.
- Preferences > N-GON Recorder: output folder, frame rate, encoder, quality, audio bitrate, ffmpeg path.