# FlowCut

A WinUI 3 video cutter built on FFmpeg.

## Features

* **Simple mode** (default): a video player with one trim bar and a Save a copy button. Save fast with no quality loss, or with exact frames.
* **Advanced mode** (turn it on in Settings): multiple segments, a zoomable timeline with keyframe markers, frame and keyframe stepping, snapshots, merging, and video, audio-only or GIF output with codec, quality and GPU encoding options.
* **Extras**: text overlay, speed, color adjustments, rotate and flip, fades, volume, loudness normalization and background music.
* **Tabs and folders**: open several videos at once as tabs, and use the arrows at the edges of the video to move through the other videos in the folder.
* **Lossless cuts** copy the original streams. **Frame-accurate cuts** re-encode, and any extra turns that on automatically.

## Keys

| Key | Action |
|---|---|
| Space | Play or pause |
| Left / Right | Previous or next frame |
| Shift+Left / Right | Previous or next keyframe (Advanced), or 5 seconds (Simple) |
| Ctrl+Left / Right | Previous or next video in the folder |
| I / O | Set start / end |
| S | Split |
| N | New segment |
| P | Play segment |
| C | Snapshot |
| Ctrl+O | Open |
| Ctrl+E | Export |

## Credits

Based on [LosslessCut](https://github.com/mifi/lossless-cut) by Mikael Finstad