# Musich Player for Windows

A native Windows (WPF, .NET 10) player for the music library that the [Musich web app](https://github.com/BenKucenski/musich)
stores in Immich. It plays the same age-encrypted "PMI" PNG packages, organizes the same kind of virtual folders, resumes where
you left off, and works offline from a local SQLite cache.

## Run

```powershell
dotnet run --project src/Musich.App
```

On first start the **Connect to Immich** page asks for:

| Field | What it is |
| --- | --- |
| Immich server | The address you open Immich at, e.g. `https://photos.example.com` |
| API key | Immich → Account Settings → API Keys. Needs `user.read`, `album.read`, `asset.read`, `asset.download`. Set the album name too (default `Music`); it must be an album you own |
| age identity | Your `AGE-SECRET-KEY-1…` or post-quantum `AGE-SECRET-KEY-PQ-1…` line (or browse to `identity.txt`; the web app's `data/identity.txt` works as it is) matching the recipient the music was encrypted for |

**Test connection** checks the server, the Music album and the key; **Save and sync library** stores them and reads the album.
The API key and identity are encrypted with Windows DPAPI (current user) before they are saved.

### Default folders

The first sync files every song into two folders at the top of the library:

* **By Artist and Album**: `Artist / Album / NN Title.mp3`, from the song's tags.
* **Imported**: the folders the songs were in on disk when they were imported into Musich. The web importer writes each
  song's relative paths into its Immich asset description (`musich-paths`, then one path per line), so this works from Immich
  alone. For songs imported before that, run `php tasks/tag_paths.php YOUR_MUSICH_EMAIL` once in the web app (its key needs
  `asset.update`). Songs with no recorded path are only in By Artist and Album.

Folder names are matched without regard to case, and the first spelling found is kept: if `Gaga` is seen first, songs
tagged `GaGa` go into `Gaga`. The same applies when you make or rename folders.

**Settings → Update from Musich** files songs that are new since the last update and leaves your own folders alone.
**Settings → Reset folders…** (asks first) deletes every folder and playlist on this PC and files all songs into the default
folders again. Offline songs, visualizations and stems are kept. **Import catalog.json…** still brings over folders organized in
the web app; after that the two catalogs do not sync.

## Using it

* **Folders**: tree on the left, list on the right. Drag to copy or move (Ctrl copies, Shift moves; the default is under
  Options), or use Copy to… / Move to… / the right-click menu. F2 renames, Del removes an extra copy (a song never drops out
  of the library).
* **Play / Resume / Start over**, Shuffle (keeps its order), Loop, Include subfolders: same rules as the web player. The queue
  and position are restored on restart (paused).
* **Playlists**: right-click a folder → Make a playlist (or Options → Playlist). A playlist (🎶) remembers its own place: the
  order, the song and the time. Play something else and come back, and Play becomes Resume and picks up there. Start over
  begins it again. A playlist always plays the songs in its subfolders too, and keeps its place when renamed or moved.
* **Offline**: Options → Save offline (selection or open folder), or Settings → "Save every song I play". Saved songs show ⬇ and
  play with no connection. They are stored in SQLite **still encrypted** and decrypted in memory only while playing.
* **Equalizer**: preamp + 10 bands (same layout/presets as the web app), your own presets are saved.
* **Stem splitting** (StemDeck): Settings → Stem splitting takes your StemDeck address. Then EQ → "Split this song into stems"
  uploads the song's decrypted audio and follows the job in the background (it survives a restart and a change of song). The
  finished stems (vocals, drums, bass, other) are kept in SQLite, sealed with AES-GCM under a key only your Windows account
  can read. "Mix stems" plays the song as its stems, with a level per stem and the web app's stem presets (Karaoke, Vocals
  only, …); your saved EQ presets remember the stem levels too. Unused stems are removed after the number of days you set.
* **Visualizer** (`V`, or ✨): spectrum bars, oscilloscope, tunnel, starburst, starfield, **Hippy mode**, stem lanes, **Lava lamps** (one lamp per stem, vocals in the middle; low, middle and high without stems; a hard hit bursts a blob). With stems
  the drawings follow the real drums, bass and vocals; without, they guess from the frequencies. Each song can remember
  its own (📌 Save, or right-click → Visualization…). `F` toggles full screen inside the visualizer, `F11` toggles full screen
  for the whole app, `Esc` leaves. Arrow keys switch visualization.
* Media keys work when the window has focus.

## Where data lives

`%LOCALAPPDATA%\MusichPlayer\musich.db` (catalog, folders, settings, EQ presets, offline audio) and `error.log`. Set the
`MUSICH_DATA` environment variable to use another folder.

## Not in this version

* Car mode, and SSH-key and plugin age identities (only `AGE-SECRET-KEY-1…` and `AGE-SECRET-KEY-PQ-1…` are supported).
* Importing or encrypting new music; use the web app's importer, then Update from Musich.

## Install from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), then double-click `install.bat`. It builds the app,
installs it to `%LOCALAPPDATA%ProgramsMusichPlayer`, adds a Start menu shortcut and offers to start it. Run it again to
update. `uninstall.bat` removes the app and the shortcut but keeps your library and settings.

## Develop

```powershell
dotnet test
```

* `src/Musich.Core`: age decryption (X25519 and post-quantum ML-KEM-768 hybrid), PMI/PNG reader, Immich client, SQLite store, folder rules, play queue, sync.
* `src/Musich.App`: WPF UI, NAudio playback + equalizer, SkiaSharp visualizer.
* `tests/Musich.Tests`: includes decrypting data made by the real `age` binary and a fake-Immich sync → offline playback test.
