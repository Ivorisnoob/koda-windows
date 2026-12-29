# Changelog

What changed in each release of Koda for Windows, newest first.

## Unreleased

- **Friends.** Add someone with a link, a code to scan or their @name, and see what they're
  playing when they choose to show you. Send songs, videos, albums and playlists with a few words,
  from any song's menu. A friend's page has what they play and played, their favourite song, and
  what the two of you keep together. Friends live in Koda Cloud, end-to-end encrypted, and work
  with Koda on Android, iPhone and Mac.
- **Listen and watch together.** Start a room from the player bar, a friend's page or the watch
  page, and everyone hears or sees the same moment, each on their own device. The room sits beside
  the page with who is here, what's next and who added it, a chat, and reactions. The host decides
  whether everyone can play, pause, skip and queue, and can hand the room to someone else.
- **Shared playlists and blends.** A playlist everyone in it adds to and reorders, listed in the
  sidebar with your own; and a blend with a friend, one mix of what you both play, new every week.
- **Your card, and who sees what.** Your name, picture, a few words and a favourite song. Nobody
  sees what you play until you turn them on, one by one, and one switch hides it from everyone.
  Compare safety codes to be sure a friend is who they say.
- **A video queue.** Play next and Add to queue in every video's menu, with the queue beside the
  player to reorder, and it plays on before YouTube's own pick.
- **Captions in your language.** Auto-translate captions in the player's settings has YouTube
  translate them into any of a hundred languages as the video plays.
- **Videos start and seek much faster.** A video starts in about a second, jumps land quickly,
  and going back to a video you just watched is almost instant. Changing the quality no longer
  interrupts it.
- **Videos look after themselves.** On a slow connection the picture gets softer instead of
  stopping, and sharpens again when the connection recovers. After a dropped connection a video
  carries on where it was. A size you pick yourself is always kept.
- **Songs start faster too.** The next three songs in the queue are made ready in the background,
  so skipping to them is instant (not on metered connections), and a song no longer stops
  because the connection dropped for a moment.
- **A proper installer.** Setup now has a welcome page and the licence, and lets you choose the
  folder and whether you want a desktop shortcut. Updates remember both.
- **Light and dark, everywhere.** With Koda set to one and Windows to the other, some pages and
  every dialog came out in Windows' colours, like dark words on a dark Listening Stats. They keep
  to Koda's now, and change with the setting while they're open.
- **A smaller download.** The installer is about a third smaller, and so is Koda once installed.

## 0.5.0 - 2026-12-20

Koda Cloud on Windows, a whole video side with 4K and picture in picture, and profiles.

### New

- **Koda Cloud.** Your likes, saved albums, playlists, listening history and profile name stay
  the same on your PC, phone, iPhone and Mac, end-to-end encrypted. Settings → Koda Cloud is a
  page of its own: create an account or join one with a QR code or a typed code, keep 24
  recovery words (checked as they're typed, and a paste fills them all), and see your plan and
  its storage, your devices with when each was last seen, and an offer to remove one not seen
  for 90 days. New accounts use koda-cloud.onrender.com; Sync Automatically is on by default.
- **Play across devices.** The player bar's Devices button lists the devices on now. While
  another device plays and nothing is loaded here, the bar becomes its remote ("Playing on …").
  Play Here brings what it plays to this PC, and Send to Device plays a song, video, album or
  playlist on another device, at once or the next time Koda opens there.
- **Keep Offline Everywhere.** Albums and playlists kept offline stay downloaded on every device,
  songs added later included, and the button shows whether an item is kept.
- **Video mode.** Off until turned on in Settings: Home, Subscriptions, Explore, Channels, search,
  channel pages and a watch page with theater mode, full screen, quality, speed, captions and a
  video bar. Lists scroll without end, signed out too.
- **Video up to 4K.** Fixed qualities play YouTube's VP9 (1080p60, 1440p, 2160p) where this PC
  decodes it, and fall back to H.264 at the same height if it fails; Auto stays adaptive.
- **On the watch page.** Like, dislike and subscribe; chapters on the scrubber and beside the time,
  with a list to jump to; SponsorBlock skipping of sponsor reads, self-promotion and subscribe
  reminders, marked on the scrubber; a picture-in-picture overlay (I) and a shortcuts list (?).
  Up Next rows show how far each video was watched.
- **Profiles.** Optional, each with its own library, signed in or on this PC.
- **Hide the sidebar.** A title bar button and Ctrl+B hide it entirely, and it comes back as it was.
- **The sleep timer fades out** over its last 30 seconds.
- **Smooth motion (experimental).** Optional GPU frame interpolation for fixed-quality
  SDR VP9 video up to 1080p, presenting at up to 120 fps. Available in video settings
  and Settings → Videos, with status, audio timing compensation, Energy Saver bypass
  and automatic fallback to native playback. Off by default.
- **Stats for nerds.** An optional video overlay with a live frame-rate graph,
  video and stream details, measured smooth-motion counters, display and output
  limits, missed ticks and CPU submission timing. Available in Settings → Videos
  and the player settings menu. Smooth motion offers 60/120 fps caps and follows
  the current display, reducing output when the PC cannot keep up.
- **Subscriptions without an account.** Signed out, Subscribe on a video or a channel
  follows the channel on this PC, and Subscriptions shows the latest from those channels,
  built from each channel's public feed. Channels lists them beside the account's.
- **Video mode comes across from Android.** Importing a Koda for Android backup now also
  brings its local subscriptions, watch history with where each video got to, video
  playlists (they appear in the sidebar under Watch History), and its hidden videos and
  blocked channels. Nothing is replaced, and importing twice adds nothing twice.
- **Video playlists and Not interested.** A video's menu can save it to a video playlist,
  hide it, or stop recommending its channel; Settings → Videos brings them back.

### Fixed

- **Signed in after a restart.** A saved YouTube Music session now loads again; every restart
  used to sign the account out without a word.
- **The mini player** follows Koda's theme rather than Windows'.

## 0.3.0 - 2026-10-29

Lossless downloads, your YouTube Music library, settings you can search, and a Koda that is
lighter on your PC.

### New

- **Lossless downloads.** Turn on Lossless downloads in Settings and point Koda at a lossless
  server you run or have access to: downloads then come down as FLAC instead of YouTube's
  streams. Koda has no server built in; it asks for the address (and a signing secret, if your
  server uses one) the first time you turn it on, and Lossless server in Settings changes it
  later. The files are kept in their own `flac` folder, named after the artist and song.
- **YouTube Music sign-in.** Sign in from Settings and your likes, saved albums, playlists and
  artists come into the library.
- **Paste a link into search.** A YouTube or YouTube Music link plays the song with its radio, or
  opens the album, playlist or artist.
- **Search in Settings.** Type to find a setting: matches are highlighted, the sections that
  don't match step aside, and there's a clear message when nothing does.
- **Zoom.** Ctrl+Plus and Ctrl+Minus scale the content from 20% to 150%, like a browser, and Koda
  remembers your choice. The title bar follows along.
- **Download marks on songs.** A song row shows whether it's waiting to download, how far along
  it is, or that it's downloaded.
- **Next up in the player bar.** The song that plays next is shown under the one playing, and it
  follows the queue when you shuffle or reorder it.
- **Your Mix's songs.** Open Your Mix from Home to see every song in it, from the card or its
  Show songs button.
- **Global and trending on Home.** A new setting turns charts and trending songs off, so Home
  shows only what matches your taste.

### Fixed

- **Closing Koda closes it.** The window used to close but leave Koda running in the background,
  using more memory every minute. Closing the window now really quits; Close to the tray still
  keeps it in the notification area, and the tray's Exit quits the same way.
- **A smaller download and install.** Koda no longer carries parts of the Windows App SDK it never
  used (its AI, machine learning, search and widgets pieces), and it keeps less in memory while
  you browse.
- **Lyrics.** Two singers in the same line stay on the left; only real duets switch sides.
  Opening Now Playing from the queue no longer stacks the lyrics over it.
- **Settings looks tidier.** Every switch sits on the right edge of its row, lined up with the
  buttons and lists, at any text size or zoom. Searching matches setting names, not words buried
  in a section's description.

## 0.2.0 - 2026-10-24

Windows catches up with the Mac: downloads, Last.fm, crossfade, Discord, and a player that keeps
your place.

### New

- **Downloads.** Download any song from its right-click menu, or a whole album or playlist from
  the Download button on its page. Two download at a time, an unfinished download carries on at
  the next launch, and the Downloads page shows the songs, the space they take and what is still
  coming. Downloaded songs play without a connection.
- **Crossfade.** The end of one song overlaps the start of the next, for 1 to 12 seconds, with
  equal-power fades so the two together stay as loud as one. Repeat one crossfades into itself.
  A skip fades the old song out quickly instead of cutting it off. With crossfade off, the next
  song is loaded ahead and starts the moment the last one ends, with no gap.
- **Normalize volume.** Loud masters come down to YouTube's -14 LUFS target, so songs play at a
  similar level. Quiet ones are left alone, never boosted.
- **Last.fm.** A Last.fm page in the sidebar connects your account with Last.fm's own approval
  page (Koda never sees your password) and connects by itself once you approve. A play counts
  once you've heard half the song or four minutes; offline plays wait and are sent in order
  later; videos are not scrobbled. The sign-in is kept in the Windows Credential Manager, never in
  a backup.
- **Discord.** Your Discord profile can show "Listening to" the song, with its cover, its artist
  and a link to it on YouTube Music. Off until you turn it on.
- **Suggest less.** From any song's menu, keep that song, or an artist on it, out of Home, Your
  Mix, radio and autoplay. Settings lists what you hid, each with Suggest again. Songs you pick
  yourself still play.
- **Share lyrics.** Right-click a lyric line (or use More on Now Playing), choose up to six lines
  and a background, and copy or save the card as an image.
- **Sleep timer.** Stop after 5 to 90 minutes, or at the end of the song; a pill on Now Playing
  counts down.
- **Song notifications.** A notification with the song and Previous, Play and Next while Koda is
  minimized or in the tray. Never while you can see the window.
- **Jump List.** Right-click Koda on the taskbar for Play/Pause, Next and Previous.
- **Settings.** New rows for normalize volume, crossfade, Last.fm, Discord, downloads, Suggest
  less and the Koda for Android import. Lyrics text size is now a slider.
- **Energy Saver.** While Windows Energy Saver is on, the moving colours behind Now Playing hold
  still.
- **The shell.** A sidebar with the library's sections, counts, your own playlists and what plays
  next; Mica and Koda's own title bar with search in it; the window opens where you left it.
- **History and Stats pages.** Every play by the day it was played, and your listening at a
  glance; both are kept in a library backup.
- **Mini player.** A small always-on-top player for while you work.
- **Skip back and ahead** buttons beside previous and next, by 5, 10, 15 or 30 seconds, also on
  Ctrl+Alt+Left and Right.
- **The Windows ways in.** Open at login, taskbar progress and thumbnail buttons, `koda://`
  links, the Windows share sheet for a song's link, and a choice of audio output.

### Fixed

- **Songs no longer jump back or start over on their own.** A pause and resume, or Windows
  rebuilding its audio pipeline (minimizing, switching devices), could send a song back to its
  first second; a network hiccup could put it back a few seconds; a seek made while audio was
  being read could be undone. All three are gone.
- **A stream that breaks keeps your place.** A song that loses its connection reloads where you
  were and keeps what was already downloaded, instead of fetching the whole song again from the
  start. A song stuck waiting on the network for 15 seconds is reloaded rather than left spinning.
- **No speakers, no endless spinner.** With no speakers or headphones connected, Koda says so at
  once instead of loading a song that can never play.
- **The position slider** can no longer get stuck after a right-click, and moves the song from the
  keyboard (arrow keys, Home, End).
- **Screen readers** read song rows as "title, artist" instead of the app's internal record text.
- **The sidebar's Up next and listening rows** are ordinary sidebar rows now, lined up with the
  rest, and no longer push the library items out of sight.
- **Home in a narrower window** keeps Your Mix beside Quick picks, with the picks filling the room,
  instead of leaving the right-hand side empty.
- Settings saved by 0.1.0, including the old lyrics size, carry over.

## 0.1.0 - 2026-10-20

The first Koda for Windows.

- Home with shelves, Your Mix, Quick picks, recently played and charts.
- Search by song, artist, album or playlist.
- Album, artist, playlist and mood pages.
- Library: liked songs, your playlists, listening history and stats.
- Queue with shuffle, repeat, Play next, drag to reorder, undo and radio continuation.
- Now Playing with the cover's palette as its background.
- Lyrics word by word, from YouLyPlus, BetterLyrics and LRCLIB.
- Media keys, the Windows media card, a tray transport and close-to-tray playback.
- Import a Koda for Android backup.
