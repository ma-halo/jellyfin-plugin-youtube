# YouTube plugin for Jellyfin 12.4

Follow YouTube creators inside Jellyfin. Everything runs on the Jellyfin server with its own copy of yt-dlp: no
companion service. Proof of concept.

- **Channels → YouTube**, different for each user: a "Live now" folder, one folder per followed creator,
  **Recently watched** and **Downloaded**, plus Jellyfin's own "Latest" row. Nobody else can browse, search or stream
  them.
- **Newest first**: every folder lists the latest release first until the viewer picks another order.
- **Recordings play like films**: full length, seek anywhere, resume where you left off. Most players take them as they
  are (no repackaging), and only the part being watched is fetched. A video that cannot be streamed that way is
  **downloaded first**, with a progress bar in the web player.
- **Subtitles** to pick in the player: the video's own, YouTube's automatic ones, and translations.
- **Live streams** play from the live edge.
- **Follow** a creator by `@name` or address, or sign in to Google and tick them in your subscriptions.
- **Search** all of YouTube, from Jellyfin's search box (`yt cats`) or the user's YouTube page.
- **Release dates** in full under cards and on a video's page (Jellyfin Web).

## Needs

- Jellyfin 12.4 on Linux (built for Windows and macOS releases of yt-dlp too, not tried there).
- The [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) plugin, for the
  entry in each user's settings.
- Outbound HTTPS to YouTube, and to GitHub if the plugin installs yt-dlp.

## Set up

1. Build, and copy `build/Jellyfin.Plugin.YouTube.dll` into `plugins/YouTube_0.1.0.0/`; restart Jellyfin.
2. Dashboard → Plugins → YouTube → **Install or update yt-dlp**. This downloads yt-dlp and Deno (the JavaScript runtime
   yt-dlp wants for YouTube) from their GitHub releases into Jellyfin's data folder. A daily scheduled task keeps
   them current. To use your own copy instead, put `yt-dlp` on the PATH or set `YTPLUGIN_YTDLP`.
3. Users open their settings → **YouTube**.

### Google sign-in (optional)

Lets a user list their subscriptions. It is not used to play anything.

1. In a Google Cloud project, enable the **YouTube Data API v3**.
2. Set up the consent screen with the scope `https://www.googleapis.com/auth/youtube.readonly`. While the app is in
   testing, add each user as a test user; Google then expires sign-ins after 7 days.
3. Create an OAuth client of the type **TVs and Limited Input devices**. A "Web application" client is refused.
4. Enter its ID and secret on the plugin's settings page.

The user presses **Connect Google** and is shown a code, with a button that copies it. A second button opens
google.com/device — in a new tab in a browser, in the device's own browser from Jellyfin's phone and desktop apps — or
they open it on any other device, and enter the code. No redirect address, public name or HTTPS is needed on Jellyfin's side.

## Settings

Dashboard → Plugins → YouTube: **Overview**, **Videos** (see below), **Playback** (preferred minimum and largest quality, formats that play
without transcoding, checking in advance), **Downloads** (allow, prefer over streaming, days to keep; what is stored), **Connection**
(cookies and proxies, see below), **Creators & Search**
(with Google sign-in), and **Users**: a table of users whose **Edit** button manages their creators, Google account,
search permission and own playback settings.

### The Videos tab

Every video listed for somebody, from followed creators and from searches, 50 to a page, with search and filters by
user, download state and media info. For each:

- **Users with access:** who has it, marked *(search)* when only a search turned it up and *(no access)* when the account
  is disabled or may not open the YouTube channel.
- **Media info:** whether it has been checked (see "Checking in advance"), and how it can be expected to play with the
  server's settings.
- **Download:** its state, with **Download**, **Stop**, **Try again** and **Delete**. A download started here uses the
  server's quality and formats, needs "Allow downloading", carries on without anybody waiting, and is removed like any
  other when nobody watches it for the set number of days. Why one failed is remembered until the server restarts.

**Download from a video's page.** In Jellyfin Web, administrators have a download button beside Play on every recording:
it downloads the video to the server at once, whether or not it could be streamed, at the quality the item's owner
wants. The button shows the progress, then that the video is there (with its quality and size). It needs "Allow
downloading" too. Stopping or deleting a download is done on the Videos tab.

### Where things are stored

In `<Jellyfin data>/youtube-plugin`, as JSON files, one for each thing, so that a damaged file costs that thing only:

| File | Holds |
|---|---|
| `settings/<group>.json` | the server's settings: `playback`, `downloads`, `checks`, `creators`, `search`, `google`, `logging` |
| `users/<user>/preferences.json`, `creators.json`, `google.json`, `search.json`, `history.json` | one user's settings, followed creators, Google sign-in, search results, and what they watched and downloaded |
| `proxies/<id>.json`, `cookies/<id>.json` | one proxy; one cookie set, cookies included |
| `downloads/<video>.<quality>.json` | the note beside each downloaded video |
| `feeds/`, `checks/` | what can be fetched again: a damaged one is simply made anew |

A save is on the disk before it takes the old file's place, so a power cut leaves the old file or the new one. Beside
each settings, user, proxy and cookie file is a spare, `<file>.copy`, holding the same as the file after every save;
deleting an entry removes both.

A file that cannot be read is listed at the top of the settings page (and, for proxies and cookies, on the **Connection**
tab) with what it costs, a **Restore** button when its copy is good, and a **Delete** button. Until one of them is used
the plugin never overwrites it, and takes the cautious side:

- **Proxy:** left out. It still counts as set up, so nothing goes to YouTube without a proxy.
- **User preferences:** the user cannot search. **Followed creators or search results:** their folders and items stay
  in Jellyfin, but cannot be played. **History:** "Recently watched" and "Downloaded" stay as they are, and nothing is
  added to them.
- **Settings:** that group takes cautious values (search off, downloading and checking off, nothing removed, folders at
  their largest), and changes to it are not saved.

- **Secret:** `secret` signs the item ids. It is kept twice (`secret.copy` carries a checksum), and either file is
  restored from the other without being asked. If both are damaged, no new items are made and search is off, while
  what is there stays and plays. Deleting it on the settings page makes a new one: every item gets a new id and Jellyfin
  forgets what was watched, so put the file back from a backup instead if you have one.

The copies are on the same disk as the files: they guard against a damaged file, not against losing the disk. Back up
`youtube-plugin/` for that.

Files of earlier versions (`proxies.json`, `cookies.json`, one file per user, `search/`, and Jellyfin's XML settings
file for the plugin) are split into these when the server starts, then removed; one that cannot be read stays and is
listed. Going back to an earlier version would start it without these settings.

## Folders for every app

Jellyfin calls the YouTube entry a "Channel" and the folders in it "ChannelFolderItem"; some apps (Wholphin on Android
TV) have no screen for those. The plugin therefore reports them to every app as a plain "Folder", which all apps open.

## Recently watched and Downloaded

Two folders beside the creators', each shown once it has something in it.

| Folder | Holds | A video leaves it |
|---|---|---|
| **Recently watched** | the last 50 videos the user played for at least 30 seconds (half of a shorter one) | when 50 others have been watched since |
| **Downloaded** | videos downloaded **for that user**: because they played one that had to be downloaded first, or pressed a download button (administrators) | when the download is removed (by default after 7 days unwatched) |

- They show the same items as the creator and search folders, so the watch position and favourites are the same
  everywhere. A video that its creator's list or the search folders no longer hold stays here, and can still be played.
- A download somebody else made, which the user only played, is not under their Downloaded.
- "Recently watched" starts with what Jellyfin knows was played before this feature. "Downloaded" starts empty: who
  asked for earlier downloads was not recorded.
- Marking a video unplayed does not take it out, and there is no button that empties these folders.
- The history is not part of the backup export.

## Order of the folders

Every folder (not the list of folders) shows the latest release first. Each app chooses its own order, so:

- **Jellyfin Web** (and the apps that show it) gets "Release date, descending" stored as the user's choice for each
  folder that has none; the sort menu shows it and any other can be picked. A folder that appeared since the page was
  loaded is listed by release date too, though its sort menu says "Folders" until the next load.
- **Other apps** ask for "by name" when nobody chose anything: that is answered by release date. So in those apps
  "name, A to Z" cannot be had (choosing it in Jellyfin Web does apply to them); every other order works.
- A creator's list only says "3 weeks ago". Videos with the same rounded date keep the order YouTube lists them in; the
  exact day is used once a video has been checked.

## Cookies and proxies

Settings → **Connection**. What is set up there is used for everything asked of YouTube with yt-dlp, for all users, and
takes effect at once.

**Cookies** sign yt-dlp in, which YouTube asks of many servers ("Sign in to confirm you're not a bot") and which
age-restricted videos need. Add as many accounts as you like, as a Netscape `cookies.txt` or the JSON of a browser
extension; only YouTube's and Google's cookies are kept. Export them from a private browser window signed in to YouTube
and then close it, or YouTube soon replaces them. Changes YouTube makes during a run are kept. **They give access to that
Google account: use one made for this.** (A `cookies.txt` placed in `youtube-plugin/`, the old way, is taken in.)

**Proxies**: HTTP, HTTPS, SOCKS4, SOCKS4a, SOCKS5 and SOCKS5h, with a user name and password where the kind takes them.
The video itself is fetched through the same proxy as it was asked for through (YouTube ties its addresses to the
asker), so streaming and downloads use the proxy's bandwidth. Google sign-in, thumbnails and installing yt-dlp do not
use it.

**Order and failover.** The first usable entry of each list is used; move entries to change the order, or switch them
off. When a request fails:

| What went wrong | What happens |
|---|---|
| The proxy cannot be reached or refuses the password | marked **failed**; the next proxy is used |
| YouTube no longer accepts the cookies, they have run out, or they hold no sign-in | marked **failed**; the next cookies are used |
| "Confirm you're not a bot", or too many requests | the next cookies and proxy are tried; what was refused **rests** 30 minutes (tried after the others), nothing is marked failed |
| The account may not see the video (age) | the next cookies are tried |
| The connection broke | the proxy is checked, and marked failed only if the check fails |
| The video is unavailable | nothing else is tried |

A failed entry is not used again until you change it (new cookies, another address or password) or press **Test** and
it passes. Test asks YouTube's connectivity address through a proxy, and for cookies asks for the account's
subscriptions.

- With proxies set up but none usable, **nothing is requested from YouTube**: the server's own address is never used
  instead. Remove all proxies to connect directly.
- With no usable cookies, YouTube is asked without signing in.

## Debug logging

Settings → Overview → **Debug logging** writes what the plugin does to `YouTube_<date>.log` in Jellyfin's log folder
(Dashboard → Logs). No restart is needed. Each line has a time and an area:

| Area | What it records |
|---|---|
| `settings` | the plugin's settings, at the top of each file and when saved |
| `search` | searches meant for YouTube, why each was answered or not, the results, the items made |
| `play` | each check and decision between streaming and downloading, and what Jellyfin is given |
| `yt-dlp` | every run: its arguments, time, exit code and error output |
| `stream`, `youtube`, `serve` | resolving, the wait, the checks; each request to YouTube (host, format number, bytes, status); each request for a file |
| `download` | starting, joining, progress by tenths, results, removals |
| `network` | which proxy and cookies each attempt used, checks, and what was marked failed or rests |
| `creator`, `channel`, `items`, `access`, `google`, `admin`, `sync` | feeds, folder listings, access rules and refusals, Google answers, administrators' changes |

Keys, sign-ins, cookies, YouTube's signed addresses and the server's stream tickets are masked, but the file shows what
users search for and play, so switch it off when done. It stops at 100 MB a day; Jellyfin's "Clean Log Directory" task
removes old files. Searches in Jellyfin that are not for YouTube are never logged.

## Searching

| Where | How | Results |
|---|---|---|
| Jellyfin's search box, any app | start with `yt` and a space: `yt cats` | in the **Videos** row, and in Channels → YouTube → **Found by search** |
| Settings → YouTube (web) | the search box there | listed there, and in Channels → YouTube → **Search results** |

Videos and live streams are found, not channels or playlists. No Google account is needed: yt-dlp does the search
(about 2 s). Other searches in Jellyfin are not sent to YouTube and are not slowed down.

- Jellyfin can only show things that exist in its database, so each result becomes an item first. That is what the two
  folders hold. A normal library search also matches those items by title (the user's own only).
- **Search results** holds the last search from the YouTube page; the next one replaces it.
- **Found by search** keeps the newest 200 results of searches made in Jellyfin, plus up to 100 older ones that were
  started or marked as a favourite. A removed video that is found again gets its watch position back.
- A video that is in a followed creator's folder is shown from there. The same video in two different folders has a
  watch position in each.
- "Clear search results" empties both folders.
- The first `yt` search waits about 3 s: a moment for the typing to finish, YouTube, and Jellyfin making the items.
  The plugin's settings page switches search off or changes how many results it asks for.

## How playback works

Each time a recording is about to play it is checked (`Streaming/PlayPreparer.cs`):

1. A download that is good enough is used.
2. It is **streamed** when YouTube has it as an MP4 file in a format ticked under "Plays without transcoding", at the
   preferred minimum quality (or the best YouTube has), and that file answers.
3. Otherwise, or when downloading is preferred, it is **downloaded** and played from the server's disk. If the download
   fails, whatever can be streamed is.

Live streams are always streamed. With downloading switched off, recordings are only streamed.

| What | Offered as | Jellyfin |
|---|---|---|
| Streamed recording, Chromium-based browsers and the WebGPU player | one MP4 file | passes it on (**direct play**) |
| Streamed recording, Firefox | the same | repackages it, no re-encoding |
| Downloaded recording | the file | plays it like any file of a library |
| Live stream; a recording that cannot be had either way; streaming with repackaging switched off | HLS | repackages it, no re-encoding |

**The wait.** For many videos YouTube names a time before which it refuses (403) the addresses it just handed out, a few
seconds as if for an advertisement. The plugin waits it out, so such a video starts a few seconds later.

**Downloads** are kept in `youtube-plugin/downloads`, shared between the users who play the same video, and removed when
nobody has watched them for the set number of days (default 7). Nothing is downloaded when less than 1 GB would stay
free. The web player holds its play request back while the download runs and shows the progress, with a Cancel button.
Other apps show their own loading spinner for up to 90 s; the download carries on, and playing again later finds it.

**One file from two.** Above 360p YouTube keeps picture and sound in separate MP4 files. Both are fragmented, indexed,
and hold no absolute positions, so the plugin presents them as one file (`Youtube/Mp4.cs`): a new header, then both
files' fragments in playing order with only track and sequence numbers rewritten. Any byte range maps to ranges of the
two originals, so nothing is converted and nothing is fetched until asked for. It is indexed twice because players look
in different places: `sidx` boxes at the start (ffmpeg, Chromium) and an `mfra` box at the end (the WebGPU player's
demuxer). Firefox reads neither and would read everything before the point sought, so it is not offered direct play.

Players never see the file's address: Jellyfin passes it on from `/Videos/…/stream.mp4`.

**HLS.** yt-dlp returns YouTube's own playlists; the plugin hands Jellyfin copies with every address replaced by its
own, and fetches a segment when Jellyfin's ffmpeg asks.

**Read-ahead.** A browser playing the file reads at its own pace (about half a minute to a few minutes ahead, depending
on the bitrate). Jellyfin's ffmpeg, when it repackages, would read everything at once, so the plugin paces it: about
60 s after a start or a seek, then 1.5× playback speed, and only a trickle while paused. YouTube's addresses expire
after about six hours and are renewed as needed.

**Formats.** H.264 plays on practically everything but YouTube has it only up to 1080p. For a higher minimum quality, tick
AV1 (streamed as it is) or VP9 (YouTube's VP9 files are WebM, so these are downloaded) if your players can show them;
otherwise the video is downloaded and Jellyfin transcodes it.

**Subtitles** are added as external tracks and fetched from YouTube only when one is picked; Jellyfin converts them for
the player. Offered: every uploaded track, the automatic one for the language spoken, and translations into the
languages on the settings page (default `en`). Live streams have none.

## Checking in advance

So that it is known before anyone presses play, every recording in a followed creator's folder (the newest first) is
checked in the background (`Library/VideoChecker.cs`): the same question to yt-dlp, and the same test of the two files,
that a play makes. The result is under **Media Info** in the video's menu, for example *Can be streamed: 1080p H.264* or
*Needs download: YouTube has no MP4 file in H.264*, with the files YouTube offers.

- **Once.** What was found is kept in `youtube-plugin/checks`, one file per video, and the video is not asked about
  again. What is stored is what YouTube offers, so the answer shown follows your current settings, and each user's own,
  without asking again. Playing a video updates it.
- **Removed with the video.** When no followed creator's feed and no user's search results list a video any more
  (unfollowed, dropped off the creator's list, results replaced or cleared, user deleted), its check is deleted.
- **Not a promise.** YouTube's addresses expire within hours, so playing still decides afresh. Search results are not
  checked in advance, only when played; live streams not at all.
- **At once when asked.** Picking **Media Info** (Jellyfin Web) for a video that has not been checked checks it right
  then, also with checking in advance switched off, and the dialog opens with the answer (after 25 s it opens without,
  and the check goes on). It rests like the checks in advance do.
- **Pace.** One video at a time, 30 s apart by default, so a few hundred videos take some hours. Requests go through
  your proxies and cookies. If YouTube asks whether this is a bot, or no proxy can be used, checking rests for 30
  minutes. A video that fails for another reason is tried again after 1 and 6 hours, then left.
- A video checked minutes after its upload may be recorded with fewer qualities than YouTube later has; playing it
  corrects that.

## Security

- **Users are kept apart** as in the ReStream plugin: unguessable per-user item ids, a `ytowner…` tag on each item that
  every other user's policy blocks (leave those in place), and a check on every API request naming an item, because
  Jellyfin 12.4 serves video streams by item id without checking the user. Both plugins can be installed together.
- **Search** sends what a user types after `yt` to YouTube, from this server's address. Only users who may open the
  YouTube channel can search. YouTube's results carry **no age rating**, so a parental rating limit does not restrict
  them: block the channel for such a user, or switch search off.
- **The internal stream and subtitle addresses** (`/YouTube/stream/…`) take no login. They answer this machine only (not a proxy on
  it), and only with a signature made by this server. Only YouTube's hosts are ever fetched.
- **yt-dlp is only given YouTube addresses** built from checked input. There is deliberately no setting for the path to
  the program.
- **Downloads** are checked against the checksum published with the same release: this catches damage, not a
  compromised release.
- **Administrators** see and change each user's followed creators, search permission, search results and playback
  settings, and can disconnect their Google account (its sign-in is never shown).
- **Proxy passwords and cookies** are stored unencrypted in files only Jellyfin's account can read, are never handed
  back by the plugin's API, are masked in its debug log, and reach yt-dlp in private files rather than on its command
  line.
- **Stored** in `<Jellyfin data>/youtube-plugin/` (files readable by Jellyfin's account only): what each user follows,
  what their searches found, and Google refresh tokens, **unencrypted**. Protect it and its backups.

## Backup export and import

The **Backup** tab on the plugin's settings page exports and imports the plugin's state as JSON.

- **Export** can include any combination of: server settings, users' creators/settings/search results, Google sign-ins,
  proxies, cookie sets and the plugin secret (the key used for item ids).
- **Import** supports:
  - **Keep existing values**: add what is missing only.
  - **Replace existing values**: update matching entries from the backup.
- **Review import** (`dryRun`) runs the same checks and pairing logic as an import, but writes nothing.
- Damaged files on this server are never overwritten by import; those entries are skipped with a reason.

The backup includes secrets (Google client secret, users' refresh tokens, proxy passwords and cookies) **unencrypted**.
Treat it like credentials.

## Limits

- Streaming needs MP4 files (or HLS); downloading needs whatever yt-dlp can fetch.
- Jellyfin keeps a video's source for 5 minutes, so a changed setting, or a deleted download, takes that long to count.
- The progress bar is in Jellyfin Web only. There is no limit on how much one user may download.
- With "Play recordings without repackaging" off, recordings are streamed as HLS, which stalls on some videos (their
  timestamps are incomplete); nothing is then downloaded unless downloading is preferred.
- Native apps (Android TV, iOS, Jellyfin Media Player) and Safari are untried. If one has trouble streaming, prefer
  downloading for that user.
- Which subtitles to show is Jellyfin's per-user setting; the languages offered are one setting for the whole server.
- **Dates.** A listing only says "3 weeks ago". The exact day is learnt when a video is checked or played; until then
  the page shows "about Nov 2026" (the year alone for anything a year old). Videos checked by an earlier version get it
  when next played. Other apps show Jellyfin's year.
- Upcoming streams and members-only videos are not covered; Shorts are not listed in creator folders.
- Searching was tried with the query shapes Jellyfin Web sends. Other apps may ask differently.
- Each creator is re-read every 10 minutes for live streams and hourly for videos. With many creators that is a lot of
  requests to YouTube from one address.
- The plugin's channels are under Channels, not Live TV: no guide or recording.

## Build and test

```bash
dotnet test Jellyfin.Plugin.YouTube.Tests
dotnet build Jellyfin.Plugin.YouTube -c Release -o build
```

With web-restream's development server (`jellyfin_dev/`): `./jf youtube install`, and `./jf youtube google` once the
client's JSON file is saved there.

For testing the sign-in without Google, `YTPLUGIN_GOOGLE_OAUTH_URL` and `YTPLUGIN_YOUTUBE_API_URL` point the plugin at a
stand-in.

## Interface other tools use

The channel name `YouTube`, and `ProviderIds.YouTubeVideo` (the video id) on each item.
