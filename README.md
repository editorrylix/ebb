<p align="center">
  <img src="src/Earshot.App/Assets/logo.png" width="72" alt="">
</p>

<h1 align="center">Ebb</h1>

<p align="center"><b>Your music steps aside for what matters.</b></p>

<p align="center">
  A tiny Windows app that keeps your music playing while you watch, call or play,
  and lowers only the music, gently and only for as long as something needs your ears.
</p>

<p align="center">
  <img src="docs/dashboard-dark.png" width="49%" alt="Ebb dashboard at night: a starry cloud sky, Google Chrome has priority, Spotify lowered to 38%">
  <img src="docs/dashboard-light.png" width="49%" alt="Ebb dashboard at dawn: pastel clouds, the same moment in light mode">
</p>

---

## The problem

You play music while you do everything else. Then a video starts, a friend talks on Discord,
or footsteps come round the corner in your game, and you're reaching for the volume.
Windows' own "communications ducking" turns *everything* down, your game included, and only
for calls.

## What Ebb does

Ebb listens to the one app that matters right now, and only that app, and moves only your music:

| Mode | What gets priority | What happens |
|---|---|---|
| **Focus** | The app in front: a video, a lesson, a stream | When it speaks or plays, the music dips. When it stops, the music drifts back. |
| **Calls** | Discord, Teams, Zoom, Slack and more | Voices come first, even when the call is in the background. |
| **Game** | 28 games out of the box, plus any you add | Footsteps, callouts and gunfire duck the music in the moment, not every bit of ambience. |

Your game, your voice chat and every other app stay exactly as loud as you set them.
If Ebb is closed mid-dip, your music volume is put back next time it starts.

<p align="center">
  <img src="docs/island-player.png" width="460" alt="The floating island: artwork, title, why the music is lower, Hold, seek, shuffle, play and repeat">
</p>

## Features

- **A floating island** at the edge of your screen: a mini player with artwork, seek,
  shuffle and repeat. It shows why the music is lower and grows only when the music steps aside.
  Drag it to any edge, or anywhere; it remembers.
- **Hold:** press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>N</kbd> to keep the music right down for a
  clutch moment, and press it again to let go. <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>M</kbd> pauses Ebb.
- **A clear dashboard:** every app Ebb hears, marked *Priority* or *Music*, with live level meters
  and the music's current volume, so you always know why it moved.
- **9 presets** (Competitive, Battle royale, Story, Voice only and more) shape how deep and how fast
  the music moves.
- **Works with** Spotify, Apple Music, TIDAL, Deezer, YouTube Music, Amazon Music, foobar2000,
  MusicBee, VLC and more. Browsers can be added too.
- **Light and dark** follow Windows.

## Private by design

Ebb runs entirely on your PC. It listens to one app's audio through Windows' per-process
loopback: never your microphone, and never sent anywhere. Nothing is recorded unless you turn on
the diagnostic recording yourself.

## Light on your PC

Ebb is built to disappear while you play. Sitting in the tray it uses well under 1% of one CPU
core. Outside games it only listens while there is music to lower, it scans processes without
full system snapshots, and it animates only what's on screen.

## Requirements

- Windows 11, or Windows 10 build 20348 or later (for per-app audio capture)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)

## Download

Grab the latest `Ebb.exe` from [Releases](https://github.com/editorrylix/ebb/releases), run it,
and play some music. There's nothing to set up.

## Why is the code public?

So you don't have to take my word for it. Ebb listens to audio, so you should be able to check
exactly what it does: no network calls, no microphone, no telemetry. Read every line.

To build it yourself:

```powershell
git clone https://github.com/editorrylix/ebb
cd ebb
.\publish.ps1              # Release build into .\publish\Ebb.exe
dotnet test tests\Earshot.Core.Tests
```

The code is split into `Earshot.Core` (capture, analysis, ducking engine; no UI) and `Earshot.App`
(WPF: dashboard, island, tray). The projects keep their original working name.

## License

Ebb is **source-available**, not open source, under the
[PolyForm Strict License 1.0.0](LICENSE). Using it is free. Copying, modifying or redistributing
the code is not allowed. Bug reports and ideas are very welcome in
[Issues](https://github.com/editorrylix/ebb/issues).

## Acknowledgements

Icons from [Lucide](https://lucide.dev) (ISC). Type set in
[Plus Jakarta Sans](https://github.com/tokotype/PlusJakartaSans) (OFL). Audio plumbing by
[NAudio](https://github.com/naudio/NAudio). Full notices in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
