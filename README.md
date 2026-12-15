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

Install on the server once. Phones, TVs and browsers can all appear in the report. The optional speed test requires a compatible web player.

## Read the dashboard

**Today's Devices** uses the server's calendar day. **Days** selects 1, 3 or 7 days, 1, 3 or 6 months, 1 year or all time. Each period ends today. The page refreshes about every 12 seconds while visible. Last Request updates every second.

| Main column | What it shows |
| --- | --- |
| Device Name | White with a green dot for an active Jellyfin session or player, grey for an inactive device. Hover or select the name for every recorded IP address. |
| Activity | Current or paused playback, or the last title if idle. Hover or select it to see titles, server dates, days ago, MB per title and individual playback starts for the selected period. |
| Last Request | Time since the latest request that returned media bytes. It shows seconds below one minute and whole minutes from 60 seconds onward. Hover for the exact time. One long-running request can keep sending data as this number grows. |
| Total Data Sent | Media plus other attributable HTTP response bodies for the selected days, in decimal MB. Hover over an amount to see the byte count. |

Devices are grouped by the ID reported to Jellyfin. Two devices with the same name can have separate rows. Clearing a browser profile or reinstalling an app can create a new device ID. Session state follows Jellyfin, so a disconnected player can remain bright until Jellyfin expires its session. Behind a proxy, addresses reflect what Jellyfin sees.

## Settings

**Auto-expand** is on by default. Checking another column raises **Maximum columns** when more room is needed. To set a fixed limit, choose a number from 4 to 13 and select **Save settings**. That turns off Auto-expand and keeps your limit when you check more columns. Turn Auto-expand back on to fit all checked columns.

Use the arrows to change the order. Device Name stays first. The four main columns are always visible. Other checked columns fill the remaining spaces in order. **Save settings** applies changes. If the table becomes wider than the screen, scroll horizontally.

| Optional column | What it shows |
| --- | --- |
| Device IP | Latest address in the selected period |
| Connection Type | Estimated network for the latest recorded address in the period, even if the Device IP column is hidden |
| Active from – to | First and last observed activity, displayed in the browser's local time |
| Average speed | Mean of successful playback-start speed tests in the period, in Mbps |
| Resource snapshot | Most recent available server readings at playback start |
| Media sent | Media stream, segment and file download bytes in MB |
| Other data | Other identified HTTP traffic including artwork, API responses and speed test payloads |
| Users | Accounts observed on this device |
| Clients | Applications observed on this device |

Speed tests and resource snapshots are **off by default**. Their checkboxes also control collection, even if the column limit hides them. The other optional checkboxes control display.

### How Connection Type works

The dashboard uses the most recent address Jellyfin recorded for the device in the selected period. CSV exports show the connection type for each row, so a device that changed networks can have several types. Classification runs locally without contacting the device.

- **Local Network** covers private LAN, loopback and link-local addresses.
- **Tailscale** covers addresses in [Tailscale's documented ranges](https://tailscale.com/docs/reference/reserved-ip-addresses) (`100.64.0.0/10` and `fd7a:115c:a1e0::/48`).
- **Direct** indicates an address outside those ranges, typically a public internet connection.
- **Unknown** means there was no usable address.

These labels are estimates. Other networks can use the same shared IPv4 range. A reverse proxy or a [Tailscale subnet router](https://tailscale.com/docs/features/subnet-routers) can expose its own LAN address to Jellyfin and make remote traffic look local. The column cannot tell whether Tailscale used a peer-to-peer link or a relay.

### How Average speed works

Enable **Show Average speed**, save and reload the server-hosted Jellyfin Web player. At the beginning of a play, the browser requests one uncached **1 MB** payload (1,000,000 bytes) from your server. It times the request through the last byte, then discards the data in memory. Seeking or resuming the same play does not trigger another download. Each completed test adds 1 MB to **Other data**.

Each result in **Mbps** equals 8 divided by the elapsed seconds. For example, a 0.1-second test gives 80 Mbps and a 0.2-second test gives 40 Mbps. If those are the only two successful tests for that device in the selected days, **Average speed** shows **60 Mbps**. Each successful test has equal weight. Click Activity to see the individual results.

A dash means no successful tests in that period. Failed tests and players without the web script, including native apps, contribute no samples. The short test includes request latency, so its result can be lower than peak bandwidth. It measures the connection to Jellyfin, independently of the media bitrate.

### Resource snapshots

Snapshots use the optional Jellyfin Resource Monitor plugin on the same server. Enable the metrics there first. A play captures available server metrics such as CPU, RAM, temperature, network, disk and GPU. A device's browser-only connection readings are separate. Open Activity to see individual snapshots. If Resource Monitor is missing, the settings page offers its repository link.

## What the numbers measure

The plugin counts successful HTTP response body writes by Jellyfin. **1 MB = 1,000,000 bytes**. Direct audio and video streams, byte ranges, HLS segments, media file downloads and supported live streams contribute to Media sent. The plugin groups media by device, item and server day. It counts the bytes in the stream sent to the client, including transcoded output. It never estimates from the full file size or the fraction watched.

For a 299 MB episode, if Jellyfin writes 149.5 MB before the stream stops, the title shows 149.5 MB. If a seek requests 2 MB of that range again, the title increases to 151.5 MB. Switching episodes starts a separate title total. A playback notification by itself adds zero bytes.

Server, proxy and player buffers can run ahead of playback. During an interruption some bytes accepted by the server may still be in transit. The report cannot prove how many bytes reached the screen or how much was watched. A request served from a downstream cache never reaches Jellyfin.

Totals cover responses that Jellyfin can attribute to a signed-in device. They exclude anonymous requests, server API keys, static web assets, WebSockets, the monitor's own reports and exports, inbound traffic, HTTP headers, network overhead and traffic outside Jellyfin. IP addresses alone are never used to guess which device received a response. Additional or custom media routes may appear under Other data.

## Storage, export and clearing history

**Enable monitoring** takes effect when toggled. Turning it off pauses collection and greys the table. Saved rows remain available for review and export. Disabling or uninstalling the entire plugin in Jellyfin also removes its dashboard when Jellyfin unloads it.

**Export selected days** and **Export all** download CSV backups to the signed-in administrator's browser. CSV rows separate media, other data and playback starts. They include raw bytes, MB, server day, UTC timestamps and available test results. Keep backups private. **Clear cache** asks for confirmation and deletes the plugin's recorded history across all dates, keeping the settings and Jellyfin's own history intact.

Activity stays in `device-activity-monitor.db` in Jellyfin's data directory until cleared. It includes device identifiers, names, account names, client apps, IPs, titles, timestamps and the selected measurements. The plugin stores no media, passwords or access tokens. Reports, address lists, exports and deletion require administrator access.

Media writes pass through a counting stream. The plugin batches increments in memory and commits them to a separate SQLite database about every 15 seconds, on report requests and on normal shutdown. An abrupt power loss can lose the unsaved batch. Daily rows combine repeated requests for the same device, account, address, client and item. Individual playback starts hold optional measurements. The database uses a schema version and indexes for day and device queries. Counting writes replaces the server's direct file-send optimization on metered responses, so CPU cost can vary with throughput.

## Build and test

Use the .NET 10 SDK to run `dotnet build src -c Release`. For a new release, increase the four-part project version and run `python3 scripts/package.py` with Python 3.10 or newer. Commit the updated manifest and its new ZIP together. Keep earlier versions and archives available. The packaging script refuses to overwrite a published version.

The integration suite runs the newest catalog ZIP with a disposable Jellyfin 12.4 server on Linux. It needs Jellyfin Web, Jellyfin FFmpeg with ffprobe beside it, Python 3.10+, iproute2, and permission to create a user and network namespace. Set the executable paths for your installation. The temporary directory needs sufficient free space for Jellyfin startup.

```bash
export JELLYFIN=/path/to/jellyfin
export JELLYFIN_WEB=/path/to/jellyfin-web
export FFMPEG=/path/to/ffmpeg
unshare -Urn bash -c 'ip link set lo up && python3 tests/transfers.py'
```

The suite creates two sample episodes and checks seeks, repeated ranges, HLS, interrupted transfers, full downloads, device separation, test averaging, CSV, administrator access, pausing, restart persistence, date filtering and clearing.

## Related plugin

[Jellyfin Resource Monitor](https://github.com/RI-Rafi/jellyfin_resources_monitor) shows live server resource metrics in the Jellyfin Web top bar and can supply playback-start snapshots to Device Activity Monitor.

[Jellyfin Resource Monitor repository manifest](https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json)

```text
https://raw.githubusercontent.com/RI-Rafi/jellyfin_resources_monitor/main/manifest.json
```
