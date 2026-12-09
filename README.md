# YouTube plugin for Jellyfin 12.4

Follow YouTube creators inside Jellyfin. Everything runs on the Jellyfin server with its own copy of yt-dlp: no
companion service. Proof of concept.

- **Channels → YouTube**, different for each user: a "Live now" folder, **All videos**, one folder per followed creator,
  **Recently watched** and **Downloaded**, plus Jellyfin's own "Latest" row. Nobody else can browse, search or stream
  them.
- **Newest first**: every folder lists the latest release first until the viewer picks another order.
- **Recordings play like films**: full length, seek anywhere, resume where you left off. Most players take them as they
  are (no repackaging), and only the part being watched is fetched. A video that cannot be streamed that way is
  **downloaded first**, with a progress bar in the web player.
- **Subtitles** to pick on a video's page and in the player: the video's own, YouTube's automatic ones, and translations.
- **Download** a video that is on the server from Jellyfin Web, to the device.
- **Live streams** play from the live edge.
- **Channels for everyone**: an administrator can give channels to all users (see below).
- **Follow** creators: search for channels, type an `@name` or paste an address, or press **Follow channel** on a video.
  A user who follows nobody is told where to do that (Jellyfin Web).
- **Search** all of YouTube, from Jellyfin's search box (`yt cats`) or the box on a YouTube folder.
- **Release dates** in full under cards and on a video's page (Jellyfin Web).

## Needs

- Jellyfin 12.4 on Linux (built for Windows and macOS releases of yt-dlp too, not tried there).
- The [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) plugin, for the
  entry in each user's settings.
- The [JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector) plugin, for the hint to users who
  follow nobody.
- Outbound HTTPS to YouTube, and to GitHub if the plugin installs yt-dlp.

## Set up

1. Build, and copy `build/Jellyfin.Plugin.YouTube.dll` into `plugins/YouTube_1.1.0.0/`; restart Jellyfin.
2. Dashboard → Plugins → YouTube → **Install or update yt-dlp**. This downloads yt-dlp and Deno (the JavaScript runtime
   yt-dlp wants for YouTube) from their GitHub releases into Jellyfin's data folder. A daily scheduled task keeps
   them current. To use your own copy instead, put `yt-dlp` on the PATH or set `YTPLUGIN_YTDLP`.
3. Users open their settings → **YouTube**.

### Google sign-in was taken out

Choosing creators from a Google account's subscriptions no longer exists. The code is kept on the branch
`archive/google-oauth`. When the plugin starts it deletes what the feature left in `youtube-plugin/` (each user's
`google.json`, and the client ID and secret in `settings/google.json`); a person can still withdraw the access at
myaccount.google.com/permissions. Creators that were chosen from subscriptions stay followed, as any other. Backups made
earlier import as before, without their sign-ins and Google settings.

## Settings

Dashboard → Plugins → YouTube: **Overview**, **Videos** (see below), **Playback** (preferred minimum and largest quality, formats that play
without transcoding, checking in advance), **Downloads** (allow, the folder to keep them in, prefer over streaming, days to keep; what is stored), **Connection**
(cookies and proxies, see below), **Creators & Search**, and **Users**: **Allow access to** (see below) and a table of
users whose **Edit** button manages their creators, search permission and own playback settings.

### Channels for everyone

Settings → **Creators & Search → Channels for everyone**. Add a channel by `@name` or address. Everyone who may use the
plugin then has its folder, and its videos in **All videos** and **Live now**, as if they followed it: watch positions
and favourites are each user's own. Changes take effect at once.

- The switch **disables** a channel: it stays in the list, is hidden from everyone and is not checked for new videos.
- **Remove** takes it off the list. A user who follows the creator themselves keeps it either way.
- It does not count towards **Creators per user**, and users cannot remove it. It is not listed in their YouTube dialog,
  which shows only what they follow themselves.

#### Automatic downloads

The newest videos of channels can be downloaded before anybody plays them. It needs **Allow downloading**. They are
downloaded in the **Preferred resolution** (no larger than the **Max allowed resolution**) and in the formats and frame
rate of **Downloads → What may be downloaded**.

| Setting | Usual value | |
|---|---|---|
| **Download most recent (default)** | 0 (none) | for every channel for everyone without a number of its own |
| **Download most recent**, on each channel | empty (the default) | 0 downloads none of it |
| **Auto download new videos for user followed channels** | off | also the channels users follow themselves |
| **Most recent** | 3 | of each such channel |

The settings under **Automatic downloads** need **Save Settings**; a channel's own number takes effect at once.

- A channel that is also one for everyone follows its own number, not **Most recent**. Only users the plugin lets in count.
  A video is downloaded once however many users follow its channel.
- "Most recent" counts recordings as the channel's folder lists them (uploads and finished streams), so no more than
  **Videos listed per creator**. Each channel shows how many are there, and why one is not.
- Downloads run one at a time, as the scheduled task **Download New Videos**, which the plugin starts within
  about a minute of something being missing. A video that fails is tried again after 1, then 6, then 24 hours; when
  YouTube asks whether this is a bot, all of them wait half an hour. Stopping the task holds them for an hour.
- A video with a copy of any quality already on the server is not downloaded again, also after raising the quality.
- The newest are **not** removed by "Delete downloaded videos after (days)". Once newer videos push one out, it is a
  download like any other: removed by that rule, or kept for ever when the days are 0.
- One deleted by hand is downloaded again while it is among the newest: lower the channel's number to stop that.
- Plays use these copies even where the preferred minimum quality (Playback) is higher.

### Who may use the plugin

**Users → Allow access to** is **All users** (the default) or **Selected users**. With *Selected users* only the users
switched on in the table's **Access** column may use YouTube; the switches take effect at once, the setting itself when
saved. A user who is not let in does not see the YouTube channel, or the YouTube entry in their own settings, and
cannot open its items, follow creators or search (nothing is sent to YouTube for them). What they followed stays
stored, and is back when they are let in. Administrators are not exempt: switch yourself on too. Should the settings
file for this be damaged, the server acts as if *Selected users* were chosen until it is restored or deleted.

**Users → Manage channel access** (on by default) keeps Jellyfin's own channel list of each user in line with that. Jellyfin
shows a channel to a user who has *Enable access to all channels* in their account, or has that channel ticked. For a user
without *all channels*, the plugin ticks the YouTube channel (only that one) while they are let in, and unticks it when they
are not, at startup, when a user's account changes, when the Access setting is saved, and when a switch in the table is
flipped. Users who have *all channels* are never changed, and no other channel is touched. Switch it off to tick the channel
yourself.

### The Videos tab

Every video listed for somebody, from followed creators and from searches, 50 to a page, with search and filters by
user, download state and media info. For each:

- **Users with access:** who has it, marked *(search)* when only a search turned it up and *(no access)* when the account
  is disabled or may not open the YouTube channel.
- **Media info:** whether it has been checked (see "Checking in advance"), and how it can be expected to play with the
  server's settings.
- **Download:** its state, with **Download**, **Stop**, **Try again** and **Delete**. **Download** lists every quality
  the download settings allow, also those below "Ignore resolutions below"; **Automatic** takes the server's quality and
  format. A download started here needs "Allow downloading", carries on without anybody waiting, and is removed like any
  other when nobody watches it for the set number of days. Why one failed is remembered until the server restarts.

**Download from a video's page.** In Jellyfin Web, every user the plugin lets in has a download button beside Play on
their recordings. What it does depends on the user's **Download button** setting (Users → Edit):

- **Automatic quality** (the usual one for everybody): pressing it starts the download in the preferred resolution at
  once, without a question.
- **Choose quality**: pressing it lists what can be picked, as below.

A user can stop a download they started, and a download somebody else started or wants goes on; an administrator stops
it for everybody.

- **Pressing it** (with **Choose quality**) lists what the video can be downloaded as under the download settings: quality, format (H.264, VP9 or
  AV1), frame rate and about how large the file will be, leaving out what is below **Ignore resolutions below** (480p at
  first). **Automatic**, at the top, names the one it would take. A
  format not ticked under "Plays without transcoding" is marked, and so is how many the settings leave out.
- Every download is an MP4 file, as it is what Jellyfin plays: there is no audio-only download and no other container.
- There is one file for each quality: picking another of a quality that is there (another format or frame rate)
  replaces it. Plays use the largest copy there is, whatever its format and even if it is below the preferred quality; nothing is
  then streamed.
- **While it downloads** the button shows the progress. Pressing it opens **Close** and **Stop**. Stopping keeps the
  copies already on the server; anybody waiting to play that download gets the video streamed, where it can be.
- **When a copy is there** the button says so (quality and size) and still opens the list, to add another. The page
  loads itself again when the download ends, to list the file's tracks.

It needs "Allow downloading". Deleting a download is done on the Videos tab.

### What may be downloaded

Settings → **Downloads → What may be downloaded**, for every download: those a play makes and those picked by hand.

| Setting | Usual value | |
|---|---|---|
| Max allowed resolution | 1080p | the most a download may be: what a user who picks the quality is offered stops here, and nothing larger is downloaded by itself |
| Preferred resolution | 720p | what a download asks for where nobody picks: the automatic downloads of channels, and the automatic quality of the download buttons. Above the max, the max applies |
| Ignore resolutions below | 480p | for the download button on a video's page only: neither its list nor its **Automatic** takes anything smaller. "Ignore none" offers all. The Videos tab and plays are not affected |
| Preferred frame rate | 30 | 30 or 60; 24 and 25 count as 30, 50 as 60. Where the format taken has no file at this rate in that resolution, its other rate is downloaded |
| Largest file (MB) | 0 (no limit) | picture and sound together; where the file that would be taken is larger, another format of that quality that fits is taken (even one that needs transcoding), else a smaller quality. A download whose size only shows once it starts is given up |
| H.264, VP9, AV1 | all ticked, in this order | the preferred one first: move them with the arrows. H.264 when none is ticked |

**Without a pick** the preferred resolution is taken (for a download a play makes: the viewer's preferred quality on the
Playback tab, 720p at first), else the next larger, else the largest below. Among files of that quality, in this order:

1. a format that plays without transcoding;
2. not HDR;
3. the format highest in the list above;
4. the preferred frame rate.

So with the usual settings: **720p, H.264, 30 frames**. With AV1 moved to the top, and ticked under "Plays without
transcoding", it is AV1 even where AV1 has only 60 and H.264 has 30.

**Frame rates** are only what YouTube made. A video filmed at 24, 25 or 30 has no other. For one filmed at 50 or 60 it
usually has 720p both ways in H.264 and VP9 but only the higher one in AV1, 1080p and above only at 50 or 60, and 480p
and below only at up to 30.

Where the settings let no download be as good as the preferred quality, a stream need not be better than what
they do let; where they let none at all, the video is streamed.

### Where things are stored

In `<Jellyfin data>/youtube-plugin`, as JSON files, one for each thing, so that a damaged file costs that thing only:

| File | Holds |
|---|---|
| `settings/<group>.json` | the server's settings: `display`, `playback`, `downloads`, `checks`, `creators`, `search`, `logging` |
| `global-creators.json` | the channels for everyone (in a backup, part of the server settings) |
| `users/<user>/preferences.json`, `creators.json`, `search.json`, `history.json` | one user's settings, followed creators, search results, and what they watched and downloaded |
| `proxies/<id>.json`, `cookies/<id>.json` | one proxy; one cookie set, cookies included |
| `<download folder>/<video>.<quality>.json` | the note beside each downloaded video (in the folder set under **Downloads**, by default `downloads/` here) |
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
- **Channels for everyone:** their folders stay, but only users who follow the creator themselves can play the videos,
  and the list cannot be changed.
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

## Web client plugins

Dashboard → Plugins → YouTube → Overview → **Web client plugins** says for each of the two plugins whether it is
installed, active, and took the plugin's script when the server started; a warning at the top appears when one did not.

| Plugin | Repository to add under Dashboard → Plugins | Without it |
|---|---|---|
| File Transformation | `https://www.iamparadox.dev/jellyfin/plugins/manifest.json` | no **YouTube** entry in users' settings, and nothing else of the plugin in Jellyfin Web |
| JavaScript Injector | `https://raw.githubusercontent.com/n00bcodr/jellyfin-plugins/main/manifest.json` | no search box, delete button or hint on the YouTube folders |

Restart Jellyfin after installing either: the scripts are registered when the server starts.

**On the YouTube folders** (this folder and the user's folders in it) Jellyfin Web gets, above the list:

- a **Search YouTube** box (switched off by Creators & Search → **Search box in the YouTube folder**, and absent for a
  user who may not search). It makes the term's folder under "Recent searches" and opens it.
- on **Recent searches**, a delete button on each search's card, beside "mark played" and "add to favourites" (see
  [Searching](#searching)).
- on a video's page, **Follow channel** beside the channel's name, or "Following".
- **Manage Channels**, beside the search box: the dialog of the user's settings (below), without leaving the folder.

### The user's YouTube dialog

Opened from **YouTube** in a user's settings, or **Manage Channels** on a YouTube folder.

- **Search channels** lists up to 15 channels matching the words, with subscribers, each with a **Follow** button.
- `@name` follows that channel at once. If there is no such channel, the words without the `@` are searched for. (When
  YouTube does not answer, the error is shown instead.) With search switched off for the user, only `@name` works.
- A channel's address or id pasted there follows it too.
- Below, the creators followed, each with **Remove**. Videos are searched for in the YouTube folders and in Jellyfin's
  search box, not here.
- **Delete all video searches** asks first: **Cancel**, **Keep favourited** (favourite videos and favourite search
  folders stay) or **Delete all**.

**The hint.** On the YouTube folder, a user who is let in and follows nobody sees "No channels followed", where to
follow some, and an **Open Settings** button. It goes within seconds of following one. It is not shown while File
Transformation is not working (there is then no entry to send them to) or while the user's list of creators is damaged.
JavaScript Injector keeps the script in its own settings, listed there as "YouTube folder pages"; uninstalling this plugin
removes it.

## Live now

Creators & Search → **Live now folder** (on by default). Off: the folder goes, "All videos" leaves live streams out, and
the checks every few minutes for live streams stop. Each creator's Live tab is then read only as often as their videos,
so streams that have finished still arrive. A live stream found by searching still plays.

The settings page has its own link in the Dashboard's side menu, under **Plugins → YouTube**.

## Scheduled tasks

Dashboard → Scheduled Tasks → **YouTube**. Each can be run by hand, and shows when it last ran.

| Task | Runs | Set by |
|---|---|---|
| **Check for New Videos** | every 60 minutes by default (at least 10) | Creators & Search → minutes between checks for new videos |
| **Check for Live Streams** | every 10 minutes by default (at least 2) | → minutes between checks for live streams; never while **Live now folder** is off |
| **Check Videos in Advance** | every 10 minutes, and after a check for new videos; works through what waits | Playback → checking in advance (off: no schedule), and the pause between videos |
| **Download Channels for Everyone** | when something is missing (no schedule of its own) | Creators & Search → automatic downloads |
| **Remove Unwatched Downloads** | every hour | Downloads → days to keep (0: no schedule) |
| **Update yt-dlp** | daily | the task alone |

The plugin sets the tasks to match its settings **when Jellyfin starts and when settings are saved**: a schedule changed
in the Dashboard lasts until then. For the two checks the interval is exactly the setting's. For the other two only on
or off follows the settings, so another interval you give them stays.

After a start, whatever is older than its interval is read once at once. A creator just followed is read right away.
Looking after the folders (names, pictures, dates, descriptions) is not a task: it runs about every minute inside the
plugin and makes no regular requests to YouTube.

## Name and pictures

Settings → Overview → **Collection → Name** sets what the collection is called in Jellyfin, for everyone (empty:
YouTube; at most 80 characters). It is only the displayed name: the items, watch positions, favourites and users'
channel permissions stay. It cannot be the name of another plugin's channel, which Jellyfin would then confuse it with.
Users' settings entry stays **YouTube**.

The collection and its **Live now**, **All videos**, **Recently watched**, **Downloaded** and **Recent searches**
folders have their own pictures (drawn in `logos/folders/*.svg`; the PNGs in the plugin are in `Jellyfin.Plugin.YouTube/Images`). A picture
you set yourself in Jellyfin ("Edit images") is left as it is. Both are applied within about a minute of a start or a
save; an app may need a reload to show them.

## All videos

Beside the creators' folders: the videos of every creator the user follows in one list, newest release first. Live
streams are included; having no release date, they come last ("Live now" is the place for them). It shows the same items as the creators' folders, so the watch position and favourites are the same in
both. The first opening makes the items of creators whose folders nobody has opened, which takes a moment.

## Folders for every app

Jellyfin calls the YouTube entry a "Channel" and the folders in it "ChannelFolderItem"; some apps (Wholphin on Android
TV) have no screen for those. The plugin therefore reports them to every app as a plain "Folder", which all apps open.

## Recently watched and Downloaded

Two folders, each shown once it has something in it.

| Folder | Holds | A video leaves it |
|---|---|---|
| **Recently watched** | the last 50 videos the user played for at least 30 seconds (half of a shorter one) | when 50 others have been watched since |
| **Downloaded** | videos downloaded **for that user**: because they played one that had to be downloaded first, or pressed a download button | when the download is removed (by default after 7 days unwatched) |

- They show the same items as the creator and search folders, so the watch position and favourites are the same
  everywhere. A video that its creator's list or the searches no longer hold stays here, and can still be played.
- A download somebody else made, which the user only played, is not under their Downloaded.
- "Recently watched" starts with what Jellyfin knows was played before this feature. "Downloaded" starts empty: who
  asked for earlier downloads was not recorded.
- Marking a video unplayed does not take it out, and there is no button that empties these folders.
- The history is not part of the backup export.

## Order of the folders

In the YouTube folder the plugin's own come first, **Live now**, **All videos**, **Recently watched**, **Downloaded**,
**Recent searches**, then the followed creators by name. The plugin does this with a **Sort title** (`!1` to `!5`) on
its folders; one you change under "Edit metadata" is left as you set it.

Jellyfin Web also gets **Image type: Logo** stored for each of these folders, the wide cards that show a video's
picture whole. Like the sort order, it is only stored where the user has chosen nothing, and applies from the next
load of the page. A playlist's folder is left in the playlist's order.

**Recently watched** is the exception: "Date played, descending", the last played first. Where an earlier version had
stored release date for it, that is changed once.

Every other folder (not that list of folders) shows the latest release first. Each app chooses its own order, so:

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
asker), so streaming and downloads use the proxy's bandwidth. Thumbnails and installing yt-dlp do not use it.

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
| `creator`, `channel`, `items`, `access`, `admin`, `sync` | feeds, folder listings, access rules and refusals, administrators' changes |

Keys, sign-ins, cookies, YouTube's signed addresses and the server's stream tickets are masked, but the file shows what
users search for and play, so switch it off when done. It stops at 100 MB a day; Jellyfin's "Clean Log Directory" task
removes old files. Searches in Jellyfin that are not for YouTube are never logged.

## Searching

| Where | How |
|---|---|
| Jellyfin's search box, any app | start with `yt` and a space: `yt cats` (the results are in the **Videos** row) |
| A YouTube folder (web) | the **Search YouTube** box above the list; the term's folder opens |

Words find videos and live streams, not channels or playlists. No Google account is needed: yt-dlp does the search
(about 2 s). Other searches in Jellyfin are not sent to YouTube and are not slowed down.

### Pasting a YouTube address

Either search also takes an address (in Jellyfin's search box: `yt https://youtu.be/…`).

| Pasted | What happens |
|---|---|
| one video: `watch?v=…`, `youtu.be/…`, `/shorts/…`, `/live/…` | Jellyfin Web opens the video. If no creator or search of yours has it yet, it is added to **Recent searches → Pasted links** (the last 100) |
| a playlist: `playlist?list=…`, or a video address with `&list=…` | a folder named after the playlist, in the playlist's order. Pasting it again brings it up to date |

At most the first 200 videos of a playlist are taken, and private or deleted ones are left out. YouTube's endless mixes
(`list=RD…`), "Watch later" and "Liked" are not taken as playlists: the video in the address is. Creators' addresses
are not searched for; follow them in the user's YouTube dialog. A playlist is a copy made when pasted: it is not checked for new
videos by itself.

### Descriptions

A video's YouTube description is its **Overview** in Jellyfin; the creator's name is above it as the **Tagline**. How
much there is depends on what YouTube was asked:

| Video | Overview |
|---|---|
| from a search | the first line or two (about 160 characters), as search results give it |
| from a creator's or a playlist's list | none, as lists have no descriptions |
| checked (followed creators' videos, in advance), played, opened in Media Info, or pasted by itself | the whole description |

No extra question is asked of YouTube for this, except that videos checked by an earlier version are checked once more.
A description appears within about a minute of being learnt. An overview you edit yourself is left as you wrote it.

**Recent searches** has one folder per term, named as first typed (`yt Cats` makes **Cats**), the last searched first,
with the first result's picture. Searching a term again brings its folder up to date.

- Jellyfin can only show things that exist in its database, so each result becomes an item. A normal library search
  also matches those items by title (the user's own only).
- A video that several searches found is one item, with one watch position, shown in each of their folders. One that a
  followed creator also has is shown from the creator's folder.
- **Deleting** a search: in Jellyfin Web, every user, the bin that appears on its card under **Recent searches** (a
  touch screen, which cannot hover, has **Delete this search** in the search's folder instead); or Jellyfin's own **Delete**
  on the folder, which appears for users allowed to delete media from the YouTube channel (Dashboard → Users →
  Profile → Allow media deletion from). What other searches or creators have stays, and watched videos stay in
  "Recently watched". **Delete all video searches** is in the user's YouTube dialog.
- 25 searches are kept; older ones go unless they hold a video that was started or marked as a favourite (up to 25
  more). A term typed on within 20 seconds in Jellyfin's search box takes the place of the shorter one.
- Search results are **not** checked in advance (see [Checking in advance](#checking-in-advance)): nothing is asked
  about one until it is played, or somebody opens its Media Info or download choices.
- The first `yt` search waits about 3 s: a moment for the typing to finish, YouTube, and Jellyfin making the items.
  The plugin's settings page switches search off or changes how many results it asks for.
- Earlier versions kept two lists, "Search results" and "Found by search". Their videos become the folder of the term
  searched on the page and one called **Earlier results**.

## How playback works

Each time a recording is about to play it is checked (`Streaming/PlayPreparer.cs`):

1. A **download** on the server is used, whatever its quality (the largest of several), and YouTube is not asked. (A
   video downloaded without ever having been checked, by an earlier version, is asked about once, for its subtitles.)
2. It is **streamed** when YouTube has it as an MP4 file in a format ticked under "Plays without transcoding", at the
   preferred minimum quality (or the best YouTube has), and that file answers.
3. Otherwise, or when downloading is preferred, it is **downloaded** and played from the server's disk. If the download
   fails, whatever can be streamed is.

Live streams are always streamed. With downloading switched off, recordings are only streamed (or played from a copy
already there). A download made or deleted counts from the next play: Jellyfin would otherwise go on with what it was
told for five minutes, so the plugin makes it ask again.

| What | Offered as | Jellyfin |
|---|---|---|
| Streamed recording, Chromium-based browsers and the WebGPU player | one MP4 file | passes it on (**direct play**) |
| Streamed recording, Firefox | the same | repackages it, no re-encoding |
| Downloaded recording | the file | plays it like any file of a library |
| Live stream; a recording that cannot be had either way; streaming with repackaging switched off | HLS | repackages it, no re-encoding |

**The wait.** For many videos YouTube names a time before which it refuses (403) the addresses it just handed out, a few
seconds as if for an advertisement. The plugin waits it out, so such a video starts a few seconds later.

**Downloads** are kept in the folder set under Settings → Downloads, shared between the users who play the same video, and removed when
nobody has watched them for the set number of days (default 7). Nothing is downloaded when less than 1 GB would stay
free. The web player holds its play request back while the download runs and shows the progress, with a Cancel button.
Other apps show their own loading spinner for up to 90 s; the download carries on, and playing again later finds it.

**The download folder** is a setting, needed while downloading is allowed: type a path on the server or press **Browse…** to
walk its folders. Saving checks that the server can write there. The plugin's own folder, the one filled in on a new
server, is made when Jellyfin starts and again if the settings page finds it gone. It may be a folder with other things in it: only files
named like the plugin's notes are read, only what they name is ever removed, and a download is made in a hidden folder
inside it (`.youtube-plugin-partial`). Changing it does not move what was downloaded: those videos are not used any more
and stay where they were. A server from before this setting keeps using its own folder, which is filled in. Moving a
backup to another server brings the path along: set it again if it is not there.

**Downloading to a device.** A video that is on the server is offered by Jellyfin Web's Download (in the video's ⋮ menu) to
anybody allowed to download from this Jellyfin server and who has the video among their own: they get the MP4 file.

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
languages on the settings page (default `en`). Live streams have none. The tracks are listed on the video's page once the
video has been checked (see below; videos checked by an earlier version are asked about once more for this), and always
when it plays. For them to be offered there, Jellyfin Web needs the video's source to be an ordinary one, not the
"placeholder" every channel item has: it is given out as one when subtitles are listed. It does not depend on the item's
type (Video or Movie).

## Play next

Settings → **Playback → Allow play next** (off at first).

| Played from | After it comes |
|---|---|
| a creator's folder, a search's folder | the next **older** release: down the list, newest first |
| a playlist's folder | the next in the **playlist's own order** |

- It follows the folder you opened last that has the video; played from elsewhere (Home, All videos, Downloaded), the
  creator's folder that keeps it, else its search. Nothing follows a live stream, and live streams are not queued.
- Whether the next one **starts by itself** is each user's Jellyfin setting "Play next episode automatically"
  (Settings → Playback). The Next button is there either way.
- Players go on to a next video only from an episode of a series, so that is what they are told one of these videos is,
  when they ask about the video itself: its page then shows the channel's name above the title. What Jellyfin stores does
  not change, so watch positions and favourites stay, and folder lists look as before. Tried in Jellyfin Web only.

## Checking in advance

So that it is known before anyone presses play, every recording in a followed creator's folder (the newest first) is
checked in the background (`Library/VideoChecker.cs`): the same question to yt-dlp, and the same test of the two files,
that a play makes. The result is under **Media Info** in the video's menu, for example *Can be streamed: 1080p H.264* or
*Needs download: YouTube has no MP4 file in H.264*, with the files YouTube offers.

- **Once.** What was found is kept in `youtube-plugin/checks`, one file per video, and the video is not asked about
  again. That includes everything it can be downloaded as, which the download list is made from. Videos checked by an
  earlier version are asked about once more when that list or their Media Info is first opened. A list read within a day
  of a video coming out is read again once it is an hour old, as YouTube adds qualities for a while. What is stored is what YouTube offers, so the answer shown follows your current settings, and each user's own,
  without asking again. Playing a video updates it.
- **Removed with the video.** When no followed creator's feed, search or history lists a video any more
  (unfollowed, dropped off the creator's list, search deleted, user deleted), its check is deleted.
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
  settings.
- **Proxy passwords and cookies** are stored unencrypted in files only Jellyfin's account can read, are never handed
  back by the plugin's API, are masked in its debug log, and reach yt-dlp in private files rather than on its command
  line.
- **Stored** in `<Jellyfin data>/youtube-plugin/` (files readable by Jellyfin's account only): what each user follows,
  what their searches found and watched, **unencrypted**. Protect it and its backups.

## Backup export and import

The **Backup** tab on the plugin's settings page exports and imports the plugin's state as JSON.

- **Export** can include any combination of: server settings, users' creators/settings/search results,
  proxies, cookie sets and the plugin secret (the key used for item ids).
- **Import** supports:
  - **Keep existing values**: add what is missing only.
  - **Replace existing values**: update matching entries from the backup.
- **Review import** (`dryRun`) runs the same checks and pairing logic as an import, but writes nothing.
- Damaged files on this server are never overwritten by import; those entries are skipped with a reason.

The backup includes secrets (proxy passwords and cookies) **unencrypted**.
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

With web-restream's development server (`jellyfin_dev/`): `./jf youtube install`.

## Release

1. Raise `<Version>` in `Jellyfin.Plugin.YouTube/Jellyfin.Plugin.YouTube.csproj`.
2. `./deploy.py --changelog "What changed"`. It builds, zips, adds the version to the repository's `manifest.json` and
   uploads both to the web server named in `.creds.contabo` (`IP=`, `USERNAME=`, `PASSWORD=`; kept out of git).
   `--dry-run` uploads nothing.

Jellyfin repository: `https://download.maha.lol/jellyfin/manifest.json`. What the server's manifest already lists stays,
and a published version is only overwritten with `--replace`. `generate_manifest.py` does the packaging alone.

## Interface other tools use

The channel (`IChannel`) name `YouTube`, from which Jellyfin derives its id, and `ProviderIds.YouTubeVideo` (the video id)
on each item. The name the channel's item is shown under is the **Collection** setting.
