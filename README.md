# LAN Radio — a Jellyfin plugin

<img src="assets/lanradio.png" alt="LAN Radio: a smiling orange radio" width="480">

Turn an audiobook, album, playlist, folder, series or single item in your Jellyfin library into a
**live station**. Everyone on your home network opens a web page, taps **Tune in**, and hears (or
watches) the same thing at the same moment — like a radio station, but for your own media.

Great for listening to an audiobook together on several phones, a shared music station around the
house, or a "TV channel" of your videos.

## Features

- **Audio and video stations.** Audio streams as AAC; video as H.264 + AAC (up to 720p by default).
  An audio item on a video station is shown as a waveform.
- **In sync across devices.** Every player locks to the server's clock, so phones stay within a
  fraction of a second of each other (iPhone and Android, including Brave and Safari).
- **Built for long audiobooks.** Seek slider, ±30 s, ±5 min, type a time to jump to, and a chapter
  list. Every jump moves the station for everyone.
- **Pause for everyone / Resume for everyone**, separate from **Tune in / Leave** on one device.
  Phones in the background follow pause and resume.
- **Sleep timer.** Pause the station for everyone after 15 minutes to 2 hours, or at the end of the
  chapter. It runs on the server, so it works even when the phones are asleep. If you drifted off,
  one tap goes back to where the timer was last set.
- **Undo and bookmarks.** Take back an accidental jump, and save spots in a list everyone shares.
- **Chromecast.** Send a station to a Chromecast, Google TV or Nest speaker from any phone's
  player. Jellyfin finds the devices and drives them itself, so it works in any browser, no HTTPS
  needed. A Chromecast plays the live stream but isn't sample-synced with the phones.
- **AirPlay.** Send a station from an iPhone, iPad or Mac (Safari) to an Apple TV or AirPlay speaker.
  Like Chromecast, it isn't sample-synced with the phones.
- **Now Playing in Jellyfin.** Stations appear under My Media on Jellyfin's home page and in its top
  bar, with live status and progress. They open inside Jellyfin, and keep playing while you browse. This works in browsers and in apps that use Jellyfin's web
  interface, not in native TV apps, and can be turned off in the plugin settings.
- **Phone media controls.** The lock screen and notification controls work in browsers and in the
  Jellyfin Android app.
- **Pop out video.** Video stations can play in a small window over other apps. In the Jellyfin Android
  app this uses the app's own video player: tap **Pop out**, then press Home.
- **See where you are from the dashboard.** The LAN Radio settings page shows each station's
  live status, position, chapter and listener count.
- **Remembers where it left off.** With nobody listening, the station stops and later continues from
  the same spot, even after a server restart.
- Lock-screen info and controls on phones, with artwork from your library.
- Local network only, unless you choose to allow remote listeners.

Requires **Jellyfin 12.x**.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (or **Catalog → ⚙**) and add:
   - Name: `LAN Radio`
   - URL: `https://raw.githubusercontent.com/Geostedman/LANRadio/main/manifest.json`
2. Open **Catalog → LAN Radio → Install**, then **restart Jellyfin**.
3. Open **Dashboard → LAN Radio**, add a station, search for what it should play, and **Save**.
4. On each phone or computer, open `http://<your-jellyfin-address>:8096/Radio/`, pick the station
   and tap **Tune in**. Use the server's LAN address (for example `http://192.168.1.20:8096/Radio/`),
   not `localhost`.

Updates show up in Jellyfin's catalog like any other plugin.

### Add it to your home screen

Open a station (or the station list) on your phone, then:

- **iPhone / iPad:** use **Safari**: **Share → Add to Home Screen**. It opens full screen, like an app.
  Some other browsers, such as Brave, don't offer this.
- **Android:** browser menu **⋮ → Add to Home screen** (not available in private tabs). Over plain `http://` Android makes a shortcut
  that opens in the browser; opening full screen needs Jellyfin served over HTTPS.

## Using it

| Control | What it does |
| --- | --- |
| *(opening the page)* | If the station is live, the page tunes in by itself. Phones that block sound until the first tap show **Tap to listen**. |
| **Start the station / Tune in** | Shown when nothing is playing yet (or after you stop listening). |
| **Stop listening on this device** | Leaves on this device only. Nobody else is affected. |
| **Big round button** | **Pause for everyone / Resume for everyone.** A yellow banner shows on every device while paused. |
| Slider, −30 / +30, −5m / +5m, ⏮ ⏭ | Moves the station for everyone. |
| **📺 Cast** | Lists the Chromecasts and Google speakers on your network. Tap one to play the station on it, tap again to stop. The TV keeps playing after your phone leaves. |
| **AirPlay** | On Apple devices, once tuned in: opens Apple's picker. To stop, tap it again and pick the iPhone. |
| **🌙 Sleep timer** | Pauses the station for everyone after a set time or at the end of the chapter. Can be turned off in the plugin settings. |
| **After the sleep timer** | Choose **Go back to** (where the timer was last set) or **Continue**. |
| **Undo jump / Redo** | Takes back the latest jumps (up to 10). Shown for 15 minutes after a jump. |
| **Bookmarks** | Save the current spot, jump to a saved one, rename or remove it. Shared by everyone listening. |
| **Chapters** | Pick a chapter (or a part, for playlists and folders). |
| Tap the time | Type a time to jump to, like `14:05:00` or `2h 30m`. |

The listener controls can be turned off in the plugin settings, so only the dashboard controls the station.

**iPhone tip:** if audio stops when the screen locks, open the page once with `?player=native` at the
end of the address (for example `…/Radio/mystation/?player=native`). The phone remembers it.

## How it works

One ffmpeg process per station (using Jellyfin's own ffmpeg) encodes the current item at real-time
speed into short MPEG-TS segments. The plugin publishes them into one live HLS playlist and gives every
segment an "air time" (`EXT-X-PROGRAM-DATE-TIME`). Each player measures its offset from the server
clock and plays the segment that is on air right now, nudging its speed slightly to stay in sync.
Devices download up to a minute ahead (**Buffer for weak connections** in the settings), so a short
drop in the connection isn't heard. This adds no delay.
While paused for everyone, the station streams silence, so phones keep the page awake and resume
together.

Browsers other than Safari load [hls.js](https://github.com/video-dev/hls.js) from jsDelivr. To avoid
that internet dependency, set *HlsJsUrl* in the plugin's XML config to a local copy.

## License

[MIT](LICENSE)
