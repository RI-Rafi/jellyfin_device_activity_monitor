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

Install on the server once. Phones, TVs and browsers can all appear in the report. Passive speed measurements work for media that flows through Jellyfin, including native TV and phone playback.

## Read the dashboard

**Today's Devices** uses the server's calendar day. **Days** selects 1, 3 or 7 days, 1, 3 or 6 months, 1 year or all time. Each period ends today. The page refreshes about every 12 seconds while visible. Select **Refresh** to fetch new totals immediately. Last Request updates every second.

**Group By** controls how the dashboard combines records.

- **Each active device** is the default. Matching names share a row across addresses and device IDs. Name matching ignores capitalization and surrounding spaces. The row shows the current address of the most recently active matching session, falling back to the latest recorded address. Hover or select the name to see its IP history. Inactive devices remain visible in grey for the selected days.
- **Device IP** combines records only when the name and IP both match. A phone and TV using the same address keep separate rows. A TV seen at two addresses has two rows. The IP appears under the name when its column is hidden.

The initial order follows first recorded activity in the selected period, with later arrivals added below. Hover over a column heading or tap its label for help. Select its arrow to sort, select again to reverse the order and a third time to restore first-seen order. The selected sort stays in effect across refreshes. Resource snapshots contain multiple measurements and have no single sort value.

| Main column | What it shows |
| --- | --- |
| Device Name | White with a green dot for an active Jellyfin session or player, grey for an inactive device. Hover or select the name for every recorded IP address. |
| Activity | Current or paused playback, or the last title if idle. Hover or select it to see titles, server dates, days ago, MB per title and individual playback starts for the selected period. |
| Last Request | Time since the start of the most recent request that returned media data. The display switches from seconds to minutes at 60 seconds, to hours at 60 minutes and to days at 24 hours. Hover over the value for the exact date and time. A dash means no media request was recorded for this row in the selected period. |
| Total Data Sent | Media plus other attributable HTTP response bodies for the selected days, in decimal MB. Hover over an amount to see the byte count. |

Grouping affects the dashboard only. The underlying records and CSV preserve the original device IDs. Two physical devices with the same name at the same IP can share a row in both views. Session state follows Jellyfin, so a disconnected player can remain bright until Jellyfin expires its session. Behind a proxy, addresses reflect what Jellyfin sees.

### Why can Last Request increase during playback?

Starting a video or audio stream, fetching a new segment, seeking to a part the player needs to download, or downloading a media file can all start a new request. The counter resets to the age of that request when the dashboard receives the updated data. Browsing the library or reporting playback progress leaves the counter unchanged.

A player can stream an entire episode through one HTTP request. If it starts at 10:00 and keeps receiving data through the same request, **Last Request** will show **15 min ago** at 10:15 while **Media sent** keeps increasing. If the player requests another segment at 10:15:10 and the dashboard refreshes at 10:15:15, the counter will show **5s ago**.

## Settings

**Auto-expand** is on by default. Checking another column raises **Maximum columns** when more room is needed. To set a fixed limit, choose a number from 4 to 13 and select **Save settings**. That turns off Auto-expand and keeps your limit when you check more columns. Turn Auto-expand back on to fit all checked columns.

Use the arrows to change the order. Device Name stays first. The four main columns are always visible. Other checked columns fill the remaining spaces in order. **Save settings** applies changes. If the table becomes wider than the screen, scroll horizontally.

| Optional column | What it shows |
| --- | --- |
| Device IP | Current or most recent address for the group |
| Connection Type | Estimated network for the displayed address, even if the Device IP column is hidden |
| Active from – to | First and last observed activity, displayed in the browser's local time |
| Average speed | Media transferred per active second over up to 10 recent requests, in MB/s |
| Resource snapshot | Most recent available server readings at playback start |
| Media sent | Media stream, segment and file download bytes in MB |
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

Enable **Show Average speed** and save. Jellyfin measures the media responses it already sends. No client script, extra download, ping or playback-start test is needed. The old 1 MB test has been removed. Previously recorded test results are excluded from this metric.

The dashboard uses the **10 most recent media requests** in the selected row and date range, or fewer while data accumulates. Each interval starts when the server receives the request and ends at its latest successful write. A long stream updates the same reading while it runs. A range request, seek, segment or download that returns media bytes can add a new reading.

**Average speed = combined media MB ÷ seconds with at least one of those requests in progress.** If two transfers deliver 12 MB over four active seconds with a pause in between, the rate is 3 MB/s. Gaps between requests are excluded. When requests overlap, the shared time counts once. The oldest result drops out as the next one arrives. Hover over the rate for Mbps and the number of requests.

This measures server-side media delivery. Player buffering, server preparation, transcoding, pauses within an open response and very short transfers all affect the result. The value can differ from both playback bitrate and the maximum speed of the network. A dash means no measured transfers in the period.

### Resource snapshots

Snapshots use the optional Jellyfin Resource Monitor plugin on the same server. Enable the metrics there first. A play captures available server metrics such as CPU, RAM, temperature, network, disk and GPU. A device's browser-only connection readings are separate. Open Activity to see individual snapshots. If Resource Monitor is missing, the settings page offers its repository link.

## What the numbers measure

The plugin counts successful HTTP response body writes by Jellyfin. **1 MB = 1,000,000 bytes**. Direct audio and video streams, byte ranges, HLS segments, media file downloads and supported live streams contribute to Media sent. The plugin groups media by device, item and server day. It counts the bytes in the stream sent to the client, including transcoded output. It never estimates from the full file size or the fraction watched.

For a 299 MB episode, if Jellyfin writes 149.5 MB before the stream stops, the title shows 149.5 MB. If a seek requests 2 MB of that range again, the title increases to 151.5 MB. Switching episodes starts a separate title total. A playback notification by itself adds zero bytes.

Server, proxy and player buffers can run ahead of playback. During an interruption some bytes accepted by the server may still be in transit. The report cannot prove how many bytes reached the screen or how much was watched. A request served from a downstream cache never reaches Jellyfin.

### Android TV and separate players

A TV app can report its current title while a separate player requests the actual media. The monitor first uses Jellyfin's authenticated device identity. For a media response without that identity, it can match an existing Jellyfin device login or correlate a signed-in playback negotiation or active play with the item and client address. A matching device or play-session ID can disambiguate simultaneous players. The temporary negotiation match expires after 90 seconds. The monitor does not change how Jellyfin authorizes requests.

Ambiguous or unmatched responses stay unassigned. A player that loads a remote source directly, or reads from a file share or cache outside Jellyfin, produces no media bytes on the Jellyfin server. Earlier unrecorded transfers cannot be reconstructed.

Totals exclude unmatched requests, server API keys, static web assets, WebSockets, the monitor's own reports and exports, inbound traffic, HTTP headers, network overhead and traffic outside Jellyfin. IP addresses alone are never used to guess which device received a response. Additional or custom media routes may appear under Other data.

## Storage, export and clearing history

**Enable monitoring** takes effect when toggled. Turning it off pauses collection and greys the table. Saved rows remain available for review and export. Disabling or uninstalling the entire plugin in Jellyfin also removes its dashboard when Jellyfin unloads it.

**Export selected days** and **Export all** download CSV backups to the signed-in administrator's browser. CSV rows separate media, other data and playback starts. They include raw bytes, MB, server day, UTC timestamps and available measurements. The rolling MB/s value on a media row covers that day's device ID, name and IP. It can appear next to multiple titles and should never be summed. Keep backups private.

**Clear cache** first offers **Today's Cache** for the current server day or **All Cache** for every date. The next dialog asks for confirmation. Clearing affects all devices for that scope, regardless of the Days or Group By selection. It removes the corresponding measurements, addresses and activity while keeping plugin settings and Jellyfin's own history intact.

Activity stays in `device-activity-monitor.db` in Jellyfin's data directory until cleared. It includes device identifiers, names, account names, client apps, IPs, titles, timestamps and the selected measurements. The plugin stores no media, passwords or access tokens. Reports, address lists, exports and deletion require administrator access.

Media writes pass through a counting stream. The plugin batches increments in memory and commits them to a separate SQLite database about every 15 seconds, on report requests and on normal shutdown. An abrupt power loss can lose the unsaved batch. Daily rows combine repeated requests for the same device, account, address, client and item. Individual playback starts hold optional resource snapshots. Speed history is bounded to ten transfer intervals per server day, device ID, name and IP. The database uses a schema version and indexes for day and device queries. Counting writes replaces the server's direct file-send optimization on metered responses, so CPU cost can vary with throughput.

## Build and test

Use the .NET 10 SDK to run `dotnet build src -c Release`. For a new release, increase the four-part project version and run `python3 scripts/package.py` with Python 3.10 or newer. Commit the updated manifest and its new ZIP together. Keep earlier versions and archives available. The packaging script refuses to overwrite a published version.

The integration suite runs the newest catalog ZIP with a disposable Jellyfin 12.4 server on Linux. It needs Jellyfin Web, Jellyfin FFmpeg with ffprobe beside it, Python 3.10+, iproute2, and permission to create a user and network namespace. Set the executable paths for your installation. The temporary directory needs sufficient free space for Jellyfin startup.

```bash
export JELLYFIN=/path/to/jellyfin
export JELLYFIN_WEB=/path/to/jellyfin-web
export FFMPEG=/path/to/ffmpeg
unshare -Urn bash -c 'ip link set lo up && python3 tests/transfers.py'
```

The suite creates two sample episodes and checks seeks, repeated ranges, HLS, interrupted transfers, full downloads, device separation, native player matching, name and IP grouping, overlapping transfers, rolling averages, CSV, administrator access, pausing, restart persistence, date filtering and clearing.

## Related plugin

[Jellyfin Resource Monitor](https://github.com/RI-Rafi/jellyfin_resources_monitor) shows live server resource metrics in the Jellyfin Web top bar and can supply playback-start snapshots to Device Activity Monitor.

[Jellyfin Resource Monitor repository manifest](https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json)

```text
https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json
```
