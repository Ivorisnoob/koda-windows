<p align="center">
  <img src="src/Koda/Assets/icon.png" width="120" alt="Koda logo"/>
</p>

<h1 align="center">Koda for Windows</h1>

<p align="center">
  <b>A native music player for Windows, powered by YouTube Music.</b>
</p>

<p align="center">
  <a href="https://github.com/Ivorisnoob/koda-windows/releases/latest"><img src="https://img.shields.io/github/v/release/Ivorisnoob/koda-windows?style=for-the-badge&label=download&color=0078D4" alt="Latest release"/></a>
  <img src="https://img.shields.io/badge/Windows-11-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 11"/>
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10"/>
  <img src="https://img.shields.io/badge/WinUI%203-6750A4?style=for-the-badge&logo=windows&logoColor=white" alt="WinUI 3"/>
  <img src="https://img.shields.io/badge/license-GPL--3.0-8B4513?style=for-the-badge&label=license" alt="GPL-3.0 license"/>
  <a href="https://t.me/ivorisnoob_chat"><img src="https://img.shields.io/badge/Telegram-community-26A5E4?style=for-the-badge&logo=telegram&logoColor=white" alt="Telegram community"/></a>
</p>

Koda is a family of apps: one native app per operating system, each built with that platform's own
design system. [Koda for Android](https://github.com/Ivorisnoob/Koda) and
[Koda for iOS and macOS](https://github.com/Ivorisnoob/iKoda) are its siblings; this repository is
the Windows one - WinUI 3, Fluent, Mica, and the Windows shell's own surfaces.

No official YouTube API key, no ads in the app, and signing in to YouTube Music is optional.

Questions, bug reports and ideas are welcome in the [Telegram community](https://t.me/ivorisnoob_chat),
shared with Koda for Android and the rest of the family.

## Screenshots

<table>
  <tr>
    <td align="center"><img src="Screenshots/home.png" width="420" alt="Home"><br><sub>Home</sub></td>
    <td align="center"><img src="Screenshots/lyrics.png" width="420" alt="Lyrics, word by word"><br><sub>Lyrics, word by word</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="Screenshots/queue.png" width="420" alt="Now Playing and Up Next"><br><sub>Now Playing and Up Next</sub></td>
    <td align="center"><img src="Screenshots/artist.png" width="420" alt="Artist"><br><sub>Artist</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="Screenshots/browse.png" width="420" alt="Moods and genres"><br><sub>Moods and genres</sub></td>
    <td align="center"><img src="Screenshots/playlist.png" width="420" alt="Your playlist"><br><sub>Your playlist</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="Screenshots/stats.png" width="420" alt="Listening stats"><br><sub>Listening stats</sub></td>
    <td align="center"><img src="Screenshots/artists.png" width="420" alt="Your artists"><br><sub>Your artists</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="Screenshots/home-compact.png" width="420" alt="The sidebar folded to a rail"><br><sub>The sidebar folded to a rail</sub></td>
    <td align="center"><img src="Screenshots/settings.png" width="420" alt="Last.fm, Discord and downloads"><br><sub>Last.fm, Discord and downloads</sub></td>
  </tr>
</table>

## Download

Get the latest release from the [releases page](https://github.com/Ivorisnoob/koda-windows/releases/latest).
Both downloads are for Windows 11 on x64 and carry everything they need.

| File | What it is |
|---|---|
| `Koda-<version>-win-x64.msi` | **The installer.** Double-click it: choose a folder (your own Programs folder by default) and whether you want a desktop shortcut. No administrator rights needed. Installing a newer version replaces the old one and keeps your library. |
| `Koda-<version>-win-x64-portable.zip` | **Portable.** Unzip anywhere and run `Koda.exe`. Nothing is installed or registered. |

The release is not code-signed, so SmartScreen may say the file is unrecognised: choose
**More info**, then **Run anyway**. There is no MSIX yet - that format needs a signing certificate
Windows already trusts.

## What's in it

**Listening**

- **Home**: Your Mix, Quick picks, recently played, your top artists, charts and YouTube Music's
  own shelves.
- **Search** for songs, albums, artists and playlists, with recent searches, or paste a YouTube or
  YouTube Music link to open it.
- **Album, artist, playlist and mood pages**, each with its own hero and track list.
- **Now Playing** in the cover's own colours, with the queue beside it.
- **Lyrics, word by word**, from YouLyPlus, BetterLyrics and LRCLIB at once: the line being sung
  fills as it is sung, backing vocals sit under their line, a duet's second voice takes the right.
  Right-click a line to share it as an image.
- **Crossfade** of 1 to 12 seconds (repeat one included), gapless changes with it off, and
  **volume normalization** to YouTube's loudness target.
- **The queue**: shuffle, repeat, Play next, drag to reorder, and Autoplay that carries on with the
  radio of the last song.
- **Sleep timer**, and skip back and ahead by 5, 10, 15 or 30 seconds.

**Your library**

- Liked songs, saved albums, playlists and artists, and playlists of your own.
- **Downloads**: a song from its right-click menu, or a whole album or playlist, to play without a
  connection. Songs you play all the way through are kept too, under Ready Offline.
- **History** of every play by the day, and **listening stats**.
- **Suggest less**: keep a song or an artist out of Home, mixes, radio and autoplay.
- **Back up and restore** the whole library as one file, and **import a Koda for Android backup**.

**Connected**

- **YouTube Music**: sign in with Google to bring your liked songs, saved albums, playlists and
  artists to this PC, and keep them in step both ways. Plays heard for 15 seconds can go to the
  account's YouTube history. Signing out keeps the library here.
- **Last.fm** scrobbling, with your own API account and Last.fm's own approval page. Koda never sees
  your password, and plays made offline are sent later.
- **Discord**: show what you're playing on your profile, with the cover and a link to the song.

**Windows**

- Media keys and the Windows media card, the taskbar's progress and buttons, and a Jump List.
- Close to the tray and keep playing; a song notification while Koda is out of sight.
- A mini player that stays on top, a choice of audio output, open at login, `koda://` links and
  the Windows share sheet.
- Ctrl + and Ctrl - scale the window's content, and Ctrl 0 puts it back to 100%; the choice is
  remembered.
- Works from the keyboard and with a screen reader; follows the system theme, accent and Energy
  Saver.

See [CHANGELOG.md](CHANGELOG.md) for what changed in each release.

## Where your data lives

Settings, library, downloads and the listening cache live in your per-user local app data,
`%LOCALAPPDATA%\Koda`. Lossless (FLAC) downloads get their own folder, `%LOCALAPPDATA%\Koda\flac`,
named after the song. Set `KODA_DATA` to keep them somewhere else, for example beside a portable
copy:

```powershell
$env:KODA_DATA = 'D:\KodaData'
```

Last.fm and YouTube Music sign-ins are kept in the Windows Credential Manager on that PC, never in
the data folder or a backup. The account's name and what the library last saw on YouTube Music live
in `account.json` and `account-mirror.json` in the data folder.

## Koda Cloud (work in progress)

This branch starts the Windows port of Koda Cloud. It uses the same pinned Rust protocol client as
Android and iKoda. Settings → Koda Cloud opens its own page, laid out as Koda for Android's: before
an account, what it is and the three ways in (create, join with a code or QR scan, recover with the
24 words, each word checked against the word list as it's typed); with one, the devices on now, the
plan and its storage, the account's devices (rename, remove, last seen, and a prompt for devices
unseen for 90 days), and the account itself. New recovery words stay covered until Show the words.
A PC removed from the account says so and offers to leave; state that can't be opened offers to set
up again. Keys are kept separately for each Windows profile in Credential Manager.

This is not Cloud parity yet. It syncs likes, saved albums and playlists, followed artists, your
own playlists, profile name, and (if enabled in Settings) play history. Sync Automatically is on by
default, as on Android: every five minutes, half a minute after a change here, and at once when
another device writes. It also keeps the live connection, so the player bar's Devices button can
take what another device plays (Play here) or control it, and the bar becomes that device's remote
while nothing is loaded on this PC. Keep Offline Everywhere marks your playlists, saved albums and
saved playlists and fetches tracks locally on an unmetered network; the button shows when an item is
kept. Send to Device plays by default (Open There is the other choice) and uses the live connection
or the encrypted inbox for an offline device.

Friends come with the account when the server has them: adding by link, code or @name, what friends
play, sending items, rooms to listen or watch together, shared playlists and blends. The Rust client
holds all of that protocol too; `Koda.Core/Cloud/Friends` reads its state and keeps a room in step,
and `src/Koda/Friends` draws it. `koda-cloud://invite` links open Koda.

Hardware camera, Windows playback and Windows-to-phone device testing are still outstanding. Do not use
this preview as the only device on an account or as the only copy of any Cloud data.

Build the native DLL from an up-to-date stable Rust toolchain and Visual Studio's MSVC workload,
then pass it to the app build (CI and the release script do this automatically):

```powershell
.\scripts\build-cloud-client.ps1 -Destination "$PWD/artifacts/native/x64"
dotnet build src\Koda\Koda.csproj -p:Platform=x64 "-p:KodaCloudClientPath=$PWD/artifacts/native/x64/koda_client.dll"
```

### Release checks for Koda Cloud

Use the PR’s unsigned portable Windows x64 artifact, a current iKoda or Android beta, and a
**disposable** Cloud account. The automated check starts a local server and uses the real Rust
DLL; it does not drive the WinUI, audio devices, or a phone.

| Candidate | Verify across devices |
|---|---|
| Pairing | Windows → phone by QR, then phone → Windows by camera and typed code. Verify six digits; decline mismatched digits and confirm no device was added. Restart Windows; its existing device should reopen. |
| Library | Add/unlike a song, save/unsave an album or playlist, follow/unfollow an artist. Restart one device and check that neither deleted items nor another Windows profile’s changes reappear. |
| History and playlists | Play a song, delete one play, then check both devices. Rename a playlist on one and reorder it offline on the other; reconnect and check both edits survive without duplicates. Check history disabled. |
| Offline | Mark an own playlist, saved playlist and saved album from either side. Confirm Windows waits on a metered connection, downloads on unmetered, and retains manual and overlapping downloads when a mark is removed. |
| Live and handoff | Test play/pause, seek, skip and volume in both directions, including a brief reconnect. Play Here must carry position, queue, repeat and shuffle; the source pauses only after acknowledgement, and history and Last.fm count one play. On a failed transfer the source should keep playing. |
| Send to Device | Play and open a song and a collection with both devices online. Repeat offline; check once-only delivery, an old Play request opens instead, and valid late messages don’t start unexpectedly. |
| Friends | Become friends by link, by code and by @name, from both sides; decline one. Turn on Show what I play for one friend and check only they see it, then hide from everyone. Send a song and a video with a note. Compare safety codes. Remove and block, and check it ends on both. |
| Rooms | Host on Windows with a phone in the room, then the other way round, with songs and with a video. Play, pause, seek, skip and queue from both with Everyone can control on, then off. Check the two sound together, also after a dropped connection. Hand over the host, leave, and end the room. |
| Shared playlists and blends | Add, move and remove on both at once and check nothing is lost. Leave one, delete another. Make a blend and end it. |
| Recovery and removal | On the disposable account only, recover with the 24 words, replace them, remove a device, confirm it can’t sign back in, and exercise restoring state onto a new device. |

## Building from source

You need Windows 11 (22H2 or newer) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build src\Koda\Koda.csproj -p:Platform=x64
dotnet test tests\Koda.Core.Tests
```

The app is unpackaged and self-contained and runs straight from
`src\Koda\bin\x64\Debug\net10.0-windows10.0.26100.0\Koda.exe`.

The release artifacts - the portable zip, the MSI, and the MSIX when a signing certificate is
given - come from one script. The MSI is built with the [WiX Toolset](https://wixtoolset.org)
(`dotnet tool install --tool-path <path> wix --version 5.0.2`), from `installer/Koda.wxs`.

```powershell
.\scripts\build-release.ps1
.\scripts\build-release.ps1 -CertificateThumbprint <thumbprint>
```

## Repository layout

| Path | What it is |
|---|---|
| `src/Koda` | The WinUI 3 app: shell, pages, playback, lyrics, system integration. |
| `src/Koda.Core` | The engine: InnerTube client, parsers, audio transport and store, library, lyrics, downloads, Last.fm, Discord, and the YouTube Music account. |
| `tests/Koda.Core.Tests` | Offline tests, driven by recorded responses in `Fixtures`. |
| `installer` | The WiX project for the MSI. |
| `scripts` | The release build script. |

The engine talks to YouTube's InnerTube endpoints directly. Responses are recorded into fixtures
and the parsers are written against those, so the test suite runs offline and needs no account.

## Community

Join the [Koda Telegram community](https://t.me/ivorisnoob_chat) for releases, help and feedback
on every Koda, Windows and Android alike. Bugs can also go to the
[issue tracker](https://github.com/Ivorisnoob/koda-windows/issues).

## License

GPL-3.0, like the rest of the family. See [LICENSE](LICENSE).

Koda is an independent project and is not affiliated with Google, YouTube, Last.fm or Discord.
