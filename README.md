<p align="center">
  <img src="src/Earshot.App/Assets/logo.png" width="96" alt="Ebb logo">
</p>

<h1 align="center">Ebb</h1>

<h3 align="center">Your music steps aside for what matters.</h3>

<p align="center">
  Keep Spotify playing while you game, watch and call.<br>
  Ebb lowers <b>only your music</b>, only when something needs your ears, then brings it back. Automatically.
</p>

<p align="center">
  <a href="https://github.com/editorrylix/ebb/releases/latest"><img src="https://img.shields.io/badge/Download_for_Windows-free-3A4FC9?style=for-the-badge&logo=windows11&logoColor=white" alt="Download Ebb for Windows, free"></a>
</p>

<p align="center">
  <a href="https://github.com/editorrylix/ebb/releases"><img src="https://img.shields.io/github/downloads/editorrylix/ebb/total?style=flat-square&color=2EA043&label=downloads" alt="Total downloads"></a>
  <a href="https://github.com/editorrylix/ebb/releases/latest"><img src="https://img.shields.io/github/v/release/editorrylix/ebb?style=flat-square&color=1B2A78&label=version" alt="Latest version"></a>
  <img src="https://img.shields.io/badge/Windows-10_%7C_11-0078D4?style=flat-square" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/size-5_MB-6E56CF?style=flat-square" alt="5 MB">
  <a href="https://github.com/editorrylix/ebb/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/editorrylix/ebb/build.yml?style=flat-square&label=build" alt="Build status"></a>
</p>

---

## Stop alt-tabbing to the volume mixer

> 🎧 Spotify's going. Footsteps behind you. You alt-tab to the volume mixer. **You're dead.**
>
> 📺 A video starts. You can't hear a word. Pause the music, play the video, **forget to unpause.**
>
> 🎙️ Your friend says something on Discord. **"Wait, say that again?"**

Windows' built-in fix turns down **everything**, your game included, and only for calls.

**Ebb does it for you: in the background, only to your music, only for as long as it's needed.**

https://github.com/user-attachments/assets/e81f0dcf-4938-4606-a6e1-0a93bb48862f

<p align="center"><sub>50 seconds, sound on: watch the music dip under the footsteps.</sub></p>

## Three things get priority

<table>
  <tr>
    <td width="33%" valign="top">
      <h3>🎮 Your game</h3>
      Footsteps, callouts and gunfire dip the music <b>for that moment</b>, not for every bit of
      ambience. 28 games built in, add any other.
    </td>
    <td width="33%" valign="top">
      <h3>📺 The app in front</h3>
      A video, a lesson or a stream starts talking: the music steps aside. It stops: the music
      drifts back.
    </td>
    <td width="33%" valign="top">
      <h3>📞 Calls</h3>
      Discord, Teams, Zoom, Slack and more. Voices come first, even when the call is in the
      background.
    </td>
  </tr>
</table>

Only your music moves. Your game, your voice chat and every other app stay exactly as loud as you set them.

## The island

<table>
  <tr>
    <td width="50%"><img src="docs/island-player.png" alt="The Ebb island: a floating mini player with artwork, seek, shuffle, repeat and a Hold button"></td>
    <td width="50%" valign="top">
      <ul>
        <li>A tiny pill at the edge of your screen that <b>shows why</b> the music moved.</li>
        <li>Hover it for a full player: artwork, seek, shuffle, repeat.</li>
        <li><b>Hold</b> (<kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>N</kbd>) keeps the music right down for a clutch round.</li>
        <li>Drag it to any edge, or anywhere. It remembers.</li>
      </ul>
    </td>
  </tr>
</table>

## The dashboard

<p align="center">
  <img src="docs/dashboard-dark.png" width="49%" alt="Ebb dashboard in dark mode: Google Chrome has priority, Spotify lowered to 38%">
  <img src="docs/dashboard-light.png" width="49%" alt="Ebb dashboard in light mode, the same moment">
</p>

Every app Ebb hears, marked *Priority* or *Music*, with live levels, so you always know why the
volume moved. Nine presets (Competitive, Battle royale, Story, Voice only…) set how deep and how fast.
Light and dark follow Windows.

## Built to disappear

<table>
  <tr>
    <td align="center" width="25%"><h2>5 MB</h2>the whole app</td>
    <td align="center" width="25%"><h2>~0.1%</h2>of one CPU core at rest</td>
    <td align="center" width="25%"><h2>~25 MB</h2>of memory</td>
    <td align="center" width="25%"><h2>0</h2>network calls</td>
  </tr>
</table>

**Private by design.** Ebb runs entirely on your PC. It hears one app at a time through Windows'
per-app audio capture: never your microphone, never recorded, never sent anywhere.

## Download

1. Get it from [**Releases**](https://github.com/editorrylix/ebb/releases/latest):
   - **`Ebb.exe`** (5 MB). It needs the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0); Windows offers it on first run if it's missing.
   - **`Ebb-standalone.zip`** (69 MB). Nothing to install: unzip and run.
2. Play some music. That's it.

Works with Spotify, Apple Music, TIDAL, Deezer, YouTube Music, Amazon Music, foobar2000,
MusicBee, VLC and more.

## FAQ

<details>
<summary><b>Will it turn down my game or Discord?</b></summary>
No. Ebb only ever changes your music apps' volume in the Windows mixer. Everything else stays where you set it.
</details>

<details>
<summary><b>Does it work with YouTube, Netflix or Twitch in my browser?</b></summary>
Yes. Whatever app is in front gets priority, browsers included.
</details>

<details>
<summary><b>Does it listen to my microphone or send anything online?</b></summary>
No. It hears only the one app that has priority, on your PC, and makes no network calls at all.
The code is public so you can check.
</details>

<details>
<summary><b>Does it work on Windows 10?</b></summary>
Yes, on Windows 10 version 2004 or later (check with <code>winver</code>), and on Windows 11. Ebb uses
Windows' per-app audio capture, the same feature OBS uses for its application audio source.
</details>

<details>
<summary><b>Windows SmartScreen warns me. Is it safe?</b></summary>
The app isn't code-signed yet, so Windows doesn't recognise it. Choose <i>More info</i>, then
<i>Run anyway</i>. Every line of the source is here to read.
</details>

## Why is the code public?

So you don't have to take my word for it. Ebb listens to audio, so you should be able to see
exactly what it does.

<details>
<summary>Build it yourself</summary>

```powershell
git clone https://github.com/editorrylix/ebb
cd ebb
.\publish.ps1              # Release build into .\publish\Ebb.exe
dotnet test tests\Earshot.Core.Tests
```

`Earshot.Core` holds capture, analysis and the ducking engine (no UI). `Earshot.App` is the WPF
dashboard, island and tray. The projects keep their original working name.
</details>

## License

**Source-available**, not open source: [PolyForm Strict 1.0.0](LICENSE). Using Ebb is free.
Copying, modifying or redistributing the code is not allowed. Bugs and ideas are welcome in
[Issues](https://github.com/editorrylix/ebb/issues).

<sub>Icons: [Lucide](https://lucide.dev) (ISC). Type: [Plus Jakarta Sans](https://github.com/tokotype/PlusJakartaSans) (OFL).
Audio: [NAudio](https://github.com/naudio/NAudio). Demo video made with [Remotion](https://github.com/remotion-dev/remotion)
from real frames of the app; music "Chill Wave" by Kevin MacLeod ([incompetech.com](https://incompetech.com)),
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Full notices in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).</sub>
