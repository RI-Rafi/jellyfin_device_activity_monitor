<img src="assets/device-activity-monitor.png" alt="Device Activity Monitor" width="144">

# Device Activity Monitor

Device Activity Monitor is a Jellyfin 12.4 server plugin for administrators. It shows which devices received data, what they played and how many megabytes Jellyfin sent for each title. It has its own dashboard page and adds nothing to the top bar.

## Install

1. Open **Dashboard → Plugins → Manage Repositories** and add a repository named **Device Activity Monitor**.
2. Paste the following URL and save.

   ```text
   https://raw.githubusercontent.com/RI-Rafi/jellyfin_device_activity_monitor/main/manifest.json
   ```

3. Open the **Catalog**, install **Device Activity Monitor** and restart Jellyfin.
4. Open **Dashboard → Plugins → Device Activity Monitor**. Collection starts when the plugin loads.

**Upgrading from 1.0.0.5 or earlier?** Install version 1.0.0.6 through Jellyfin and restart the server. Your existing activity database stays in place. You only need a CSV to recover missing history or move it from another installation.

Install on the server once. Phones, TVs and browsers can all appear in the report. Passive speed measurements work for media that flows through Jellyfin, including native TV and phone playback.

## Read the dashboard

**Today's Devices** uses the Jellyfin server's calendar day. **Days** offers 1, 3 or 7 days, 1, 3 or 6 months, 1 year or all time. These periods end today. The dashboard refreshes every 10 seconds by default while visible. Change this in **Settings → Dashboard refresh interval**. Select **Refresh** for an immediate update. Last Request updates every second.

Select the **MB sent** total beside the device count to switch to GB. Select it again to return to MB. Hover over that figure for the other unit. This affects only the summary. The table stays in MB. For traffic totals the monitor uses the 1,024 convention, so **1,024 MB = 1 GB**. Both displays use the original byte count before rounding.

### Select specific dates

Open **Days → Select Date**. The arrows move between months with recorded activity. Grey dates have no records and cannot be selected.

- Select a date to replace the selection. Hold **Ctrl** or **⌘** to add or remove individual dates. On touchscreens, turn on **Select multiple days**.
- Hold **Shift** and select another date to include the recorded days between the two, even across months. **Ctrl+Shift** or **⌘+Shift** adds that range to the selection.
- Choose **Apply**. The menu now reads **Selected days**. Hover over it for the dates. The table, Activity history and **Export selected days** use exactly those server dates. Reopen **Select Date** to edit the selection.

### Device groups and status

**Group By** controls how the dashboard combines records.

- **Each active device** is the default. Matching names share a row across addresses and device IDs. Name matching ignores capitalization and surrounding spaces. The row shows the current address of the most recently active matching session, falling back to the latest recorded address. Hover or select the name to see its IP history. Inactive devices remain visible in grey for the selected days.
- **Device IP** combines records only when the name and IP both match. A phone and TV using the same address keep separate rows. A TV seen at two addresses has two rows. The IP appears under the name when its column is hidden.

The monitor decodes names when reading records, including activity saved before this fix. For example, `Demo%27s+Phone`, `Demo's+Phone` and `Demo's Phone` appear as **Demo's Phone**. Encoded spaces, apostrophes and Unicode names work in both groups, IP history, media history and exports. A trailing plus in a model name such as `Phone+` is preserved. You do not need to clear the cache. Raw device IDs still associate playback and session state with the correct records. Sharing an IP alone never joins different names.

Rows start in order of first recorded activity in the selected period. A new arrival goes below earlier devices. Hover over a column heading or tap its label for help. The Device Name arrow sorts alphabetically, then in reverse, then restores first-seen order. The other sort arrows work the same way. A manual data refresh retains your sorting. Reloading or reopening the page resets it. Resource snapshots have no single sort value.

The dot before a device name follows Jellyfin's session state. **White** means connected, **green** means playing and **yellow** means paused. When Jellyfin reports a disconnect or the monitor detects an expired session, the dot turns **red for one minute**. Then the entire row and dot turn grey. A lost network connection may take time to expire in Jellyfin. The brief disconnect indicator is kept in memory. A selection that excludes today shows historical activity without live playback.

The grey icon beside a name is a guess based on the device name and client, such as TV, phone, tablet or Chrome. Select it to choose another icon or **Auto**. This preference stays in the current browser for matching names on this server. It does not modify Jellyfin's device records.

| Main column | What it shows |
| --- | --- |
| Device Name | Shows the status dot, name and editable icon. Hover over or select the name for its recorded IP addresses. The column stays pinned during horizontal scrolling. |
| Activity | Current or paused playback, or the last title while idle. Hover or select for the play position, runtime and remaining minutes, followed by titles, dates, MB per title and individual playback starts. The countdown pauses with playback. Live streams or clients without timing data may omit some times. |
| Last Request | Time since the start of the most recent request that returned media data. The display switches from seconds to minutes at 60 seconds, to hours at 60 minutes and to days at 24 hours. Hover over the value for the exact date and time. A dash means no media request was recorded for this row in the selected period. |
| Total Data Sent | Media plus other attributable HTTP response bodies for the selected days, in MB. Hover over the amount to see GB. |

Grouping affects the dashboard only. The underlying records and CSV preserve the original device IDs. Two physical devices with the same name at the same IP can share a row in both views. Session state follows Jellyfin, so a disconnected player can remain bright until Jellyfin expires its session. Behind a proxy, addresses reflect what Jellyfin sees.

### Why can Last Request increase during playback?

Starting a video or audio stream, fetching a new segment, seeking to a part the player needs to download, or downloading a media file can all start a new request. The counter resets to the age of that request when the dashboard receives the updated data. Browsing the library or reporting playback progress leaves the counter unchanged.

A player can stream an entire episode through one HTTP request. If it starts at 10:00 and keeps receiving data through the same request, **Last Request** will show **15 min ago** at 10:15 while **Media sent** keeps increasing. If the player requests another segment at 10:15:10 and the dashboard refreshes at 10:15:15, the counter will show **5s ago**.

## Settings

**Dashboard refresh interval** offers 1, 3, 5, 10 or 30 seconds, or 1 minute. **Save settings** applies the selected interval immediately. Automatic requests pause while the page is hidden, Settings is open or monitoring is off. A slow report finishes before the next automatic request can start. Shorter intervals make more dashboard requests. They do not change how often the server counts bytes, measures speed or saves batches. Last Request and the playback clock still tick locally every second.

**Auto-expand** is on by default. Checking another column raises **Maximum columns** when more room is needed. To set a fixed limit, choose a number from 4 to 13 and select **Save settings**. That turns off Auto-expand and keeps your limit when you check more columns. Turn Auto-expand back on to fit all checked columns.

Use the arrows to change the order. Device Name stays first. The four main columns are always visible. Other checked columns fill the remaining spaces in order. Entries marked **hidden** are grey in Column order. **Save settings** applies changes and displays confirmation for ten seconds.

| Optional column | What it shows |
| --- | --- |
| Device IP | Current or most recent address for the group |
| Connection Type | Estimated network for the displayed address, even if the Device IP column is hidden |
| Active from – to | First and last observed activity, displayed in the browser's local time |
| Average speed | Media delivered in MB/s for the current playback or the latest three requests. Hover or tap for the comparison in Mbps. |
| Resource snapshot | Most recent available server readings at playback start |
| Media sent | Media stream, segment and file download bytes in MB. Hover for GB. |
| Other data | Other identified HTTP traffic including artwork and API responses |
| Users | Accounts observed on this device |
| Clients | Applications observed on this device |

Passive speed measurements and resource snapshots are **off by default**. Their checkboxes also control collection, even if the column limit hides them. The other optional checkboxes control display.

### How Connection Type works

The dashboard uses the current or most recent device address. CSV exports show the connection type for each row, so a device that changed networks can have several types. Classification runs locally without contacting the device.

- **Local Network** covers private LAN, loopback and link-local addresses.
- **Tailscale** covers addresses in [Tailscale's documented ranges](https://tailscale.com/docs/reference/reserved-ip-addresses) (`100.64.0.0/10` and `fd7a:115c:a1e0::/48`).
- **Direct** indicates an address outside those ranges, typically a public internet connection.
- **Unknown** means there was no usable address.

These labels are estimates. Other networks can use the same shared IPv4 range. A reverse proxy or a [Tailscale subnet router](https://tailscale.com/docs/features/subnet-routers) can expose its own LAN address to Jellyfin and make remote traffic look local. The column cannot tell whether Tailscale used a peer-to-peer link or a relay.

### How Average speed works

Check **Show Average speed**, choose **Average Transfer Speed behavior** and save. Both modes measure media responses that Jellyfin is already sending. There is no speed-test file, client script, ping or extra media request.

- **Current playback (default)** combines requests for the same play on the same device. A seek or new stream segment contributes to that play. Starting another title or replaying the same episode starts a new average. A single open response produces a reading after data starts flowing and updates during transfer. When idle, the row shows the latest play in the selected period. The measurement is saved with the play's start date. The monitor can match early media writes that arrive up to 90 seconds before the playback notification. Clients that never report a play and standalone downloads can still contribute to Media sent. Use the three-request option to see their rates.
- **Last 3 media requests** uses the most recent three measured requests in the displayed group and date selection, or fewer while the window fills. This can span titles, devices grouped under one name and downloads. Each long-running request occupies a single slot. The oldest request drops out when another starts.

**Average speed = media bytes sent ÷ 1,000,000 ÷ active transfer seconds.** Transfer rates use decimal network units so the Mbps comparison stays consistent with Jellyfin. Time runs from receipt of a request to its latest successful write. Parallel requests share elapsed time. Gaps between requests are excluded. For example, 12,000,000 bytes sent over four active seconds gives 3 MB/s. While streaming, the monitor publishes byte updates roughly once a second and on completion. The dashboard picks them up on refresh. A dash means that no matching transfer has been measured.

#### Reading the bitrate comparison

The column always shows MB/s. Hover or tap a reading to see **Average Transfer Speed / Media Bitrate** in Mbps and the number of requests. The monitor multiplies MB/s by eight before comparing. A reading of **1.50 MB/s** becomes **12.00 Mbps**. With a 15 Mbps title the comparison is red. With a 12 Mbps or lower title it is white. Missing bitrate appears as a dash in white.

For direct playback the plugin uses the source bitrate reported by Jellyfin, with file size and duration as a fallback. For a transcode it uses Jellyfin's output bitrate when available. The three-request mode compares against active playback when it can be matched.

Treat red as a warning that the measured transfer rate was below the media bitrate. The player may already have buffered enough to continue. White cannot guarantee smooth playback. Variable bitrate peaks, pauses within an open request, transcoding, server preparation and client buffering can all change the result. This measurement cannot determine maximum network capacity.

### Resource snapshots

Snapshots use the optional Jellyfin Resource Monitor plugin on the same server. Enable the metrics there first. A play captures available server metrics such as CPU, RAM, temperature, network, disk and GPU. A device's browser-only connection readings are separate. Open Activity to see individual snapshots. If Resource Monitor is missing, the settings page offers its repository link.

## What the numbers measure

The plugin counts successful HTTP response body writes by Jellyfin. Traffic totals use **1 MB = 1,048,576 bytes** and **1 GB = 1,073,741,824 bytes**. These are binary units (MiB and GiB) displayed as MB and GB. This applies to the summary, device totals, title history, hover conversions and CSV amounts. Earlier releases displayed decimal totals. Recorded bytes stay the same. Direct audio and video streams, byte ranges, HLS segments, media file downloads and supported live streams contribute to Media sent. The plugin groups media by device, item and server day. It counts the bytes in the stream sent to the client, including transcoded output. It never estimates from the full file size or the fraction watched.

For a 299 MB episode, if Jellyfin writes 149.5 MB before the stream stops, the title shows 149.5 MB. If a seek requests 2 MB of that range again, the title increases to 151.5 MB. Switching episodes starts a separate title total. A playback notification by itself adds zero bytes.

Server, proxy and player buffers can run ahead of playback. During an interruption some bytes accepted by the server may still be in transit. The report cannot prove how many bytes reached the screen or how much was watched. A request served from a downstream cache never reaches Jellyfin.

### Android TV and separate players

A TV app can report its current title while a separate player requests the actual media. The monitor first uses Jellyfin's authenticated device identity. For a media response without that identity, it can match an existing Jellyfin device login or correlate a signed-in playback negotiation or active play with the item and client address. A matching device or play-session ID can disambiguate simultaneous players. The temporary negotiation match expires after 90 seconds. The monitor does not change how Jellyfin authorizes requests.

Ambiguous or unmatched responses stay unassigned. A player that loads a remote source directly, or reads from a file share or cache outside Jellyfin, produces no media bytes on the Jellyfin server. Earlier unrecorded transfers cannot be reconstructed.

Totals exclude unmatched requests, server API keys, static web assets, WebSockets, the monitor's own reports and exports, inbound traffic, HTTP headers, network overhead and traffic outside Jellyfin. IP addresses alone are never used to guess which device received a response. Additional or custom media routes may appear under Other data.

## Storage, export and restore

**Enable monitoring** takes effect when toggled. Turning it off pauses collection and greys the table. Saved rows remain available for review and export. Disabling or uninstalling the entire plugin in Jellyfin also removes its dashboard when Jellyfin unloads it.

**Export selected days** uses the current preset or calendar selection. **Export all** includes all recorded dates. Both download a CSV to the administrator's browser and preserve separate device IDs, media, other traffic and playback starts. CSV dates use the server day and timestamps use UTC. Backups contain private activity and should stay private.

- **Bytes** and **MB** are traffic totals. The CSV combines equivalent spellings within each matching server day, device ID, account, client, IP, record type, item and play. Distinct device IDs stay separate even if their dashboard names match. Playback start rows contribute zero traffic, so the same bytes are never counted twice.
- **Device daily rolling MB/s** covers up to three requests for one server day, device ID, name and IP. It may repeat on multiple media rows. Do not sum these speeds.
- **Playback MB/s**, **Media bitrate Mbps** and **Playback requests** describe an individual play. The export includes both speed modes regardless of which one is displayed. Missing measurements, including fields added after the activity was recorded, use `-`. A measured zero stays zero. Live dots, progress and local icon preferences are display state.
- Existing databases upgrade in place. The plugin keeps earlier totals and playback starts. It cannot recreate per-play rates for older records.

### Restore an activity CSV

1. Sign in as a Jellyfin administrator. If this server already has history, use **Export all** to keep a copy before merging.
2. At the bottom of **Settings**, open **Restore activity from CSV**. Choose one original `device-activity.csv` or dated CSV exported by this plugin. Both selected-day and full exports are supported, including the older layouts from 1.0.0.0 onward.
3. Select **Preview CSV**. Check the server dates, record count and total data in the file. Cancel to leave the history unchanged.
4. Select **Restore activity**. The result shows how many records were added, updated or unchanged and how many bytes were added. Open **Devices → Days → Select Date** to see earlier dates, or choose **All time**.

The importer uses the exact **Bytes** field, including for older decimal MB exports. It restores device details, media and other traffic, request times, play starts, and available snapshots and speed readings. A saved daily average is used only when no measured requests are available. The CSV cannot recreate the individual transfer timings or live sessions. Old active speed tests stay separate from passive playback measurements.

**How merging works.** The plugin compares the server day, device ID, decoded name, account, client, IP, record type and media item. It also compares the start time for individual plays. Repeating an identical backup adds no bytes. Separate time intervals add together. Where intervals overlap, the plugin keeps the larger byte total and the wider time range. For example, a 500 MB backup overlapping a 300 MB record adds 200 MB. The CSV contains aggregates, so the exact overlap between independently collected records cannot be reconstructed.

**File checks.** Choose a trusted, unmodified UTF-8 CSV up to 8 MiB and 50,000 rows. The server accepts one import at a time. It checks the export header, row structure, field limits, dates, addresses, snapshots and byte totals. It rejects binary data, control characters, markup and unescaped spreadsheet formula prefixes. If a row fails validation, the import writes no activity. Use the original download if a spreadsheet editor changed the format.

Preview and restore each send the file to your Jellyfin server. The plugin verifies that the file matches the preview using SHA-256, validates it again and applies the changes in one database transaction. It does not save the uploaded file or send it to an external scanner. These checks cannot establish who produced a backup or guarantee that a file is safe to open in a spreadsheet. See [OWASP's CSV injection guidance](https://owasp.org/www-community/attacks/CSV_Injection).

### Clear activity

**Clear cache** first offers **Today's Cache** for the current server day or **All Cache** for every date. The next dialog asks for confirmation. Clearing affects all devices for that scope, regardless of the Days or Group By selection. It removes the corresponding measurements, addresses and activity while keeping plugin settings and Jellyfin's own history intact.

Activity stays in `device-activity-monitor.db` in Jellyfin's data directory until cleared. It includes device identifiers, names, account names, client apps, IPs, titles, timestamps and the selected measurements. The plugin stores no media, passwords or access tokens. Reports, address lists, exports, restores and deletion require administrator access.

Media writes pass through a counting stream. The plugin batches increments in memory and commits them to a separate SQLite database about every 15 seconds, on detailed history or export requests and on normal shutdown. Dashboard refreshes read pending counts alongside a snapshot of saved records without forcing a database write. An abrupt power loss can lose the unsaved batch. Daily rows combine repeated requests for the same device, account, address, client and item. Individual playback starts hold optional resource snapshots. The monitor saves a compact speed summary per playback and up to three recent request intervals per server day, device ID, name and IP. The calendar loads recorded dates only when opened. The database uses a schema version and indexes for day and device queries. Counting writes replaces the server's direct file-send optimization on metered responses, so CPU cost can vary with throughput.

## Build and test

Use the .NET 10 SDK to run `dotnet build src -c Release`. For a new release, increase the four-part project version and run `python3 scripts/package.py` with Python 3.10 or newer. Commit the updated manifest and its new ZIP together. Keep earlier versions and archives available. The default packaging command requires a higher version.

For a fresh-install rebuild of the latest version, use `python3 scripts/package.py --repack --changelog "Release notes"`. The script preserves the earlier archive and replaces only the current catalog entry with a new ZIP URL and checksum. Jellyfin checks for a [higher version when offering updates](https://github.com/jellyfin/jellyfin/blob/master/Emby.Server.Implementations/Updates/InstallationManager.cs#L468-L473). Existing installations of that version need a reinstall to pick up the rebuild.

The integration suite runs the newest catalog ZIP with a disposable Jellyfin 12.4 server on Linux. It needs Jellyfin Web, Jellyfin FFmpeg with ffprobe beside it, Python 3.10+, iproute2, and permission to create a user and network namespace. Set the executable paths for your installation. The temporary directory needs sufficient free space for Jellyfin startup.

```bash
export JELLYFIN=/path/to/jellyfin
export JELLYFIN_WEB=/path/to/jellyfin-web
export FFMPEG=/path/to/ffmpeg
unshare -Urn bash -c 'ip link set lo up && python3 tests/transfers.py'
```

The suite creates two sample episodes and checks seeks, repeated ranges, HLS, interrupted transfers, full downloads, device separation, native player matching, name and IP grouping, encoded device names, binary traffic totals, refresh settings, overlapping transfers, both speed modes, an open response, playback timing, pause and disconnect state, CSV, administrator access, database upgrades, restart persistence, nonconsecutive dates, clearing, CSV round trips, legacy formats, overlapping backups, duplicate imports and invalid uploads.

## Related plugin

[Jellyfin Resource Monitor](https://github.com/RI-Rafi/jellyfin_resources_monitor) shows live server resource metrics in the Jellyfin Web top bar and can supply playback-start snapshots to Device Activity Monitor.

[Jellyfin Resource Monitor repository manifest](https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json)

```text
https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json
```
