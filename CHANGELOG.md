# Changelog

## 0.1.0

- First version: records the Game view's picture in Play Mode and FMOD's mix into one MP4 with ffmpeg (NVENC, AMF,
  Quick Sync or x264, AAC stereo).
- F8 and F9 start and stop recording while the Recorder window is open; rebindable in Edit > Shortcuts.
- Editor pause pauses the recording. With "Stop recording when Play stops" off, a recording spans several Play
  sessions and is joined into one file.
- Unfinished recordings (the Editor went down mid-recording) can be saved from the window.
- Recordings go to `J:\Recordings\<Product Name>` by default, or to `<project>/Recordings` when that cannot be created.
- Preferences > N-GON Recorder: output folder, frame rate, encoder, quality, audio bitrate, ffmpeg path.