# Changelog

## Unreleased

### Added
- `onl status` and `GET /api/v1/status` say which version the service runs, as `serviceVersion`, and `onl status` adds a note when that isn't the version of `onl` itself, or the service is too old to say, as after an update that couldn't restart the service. For this PC's service the note says how to restart it. `onl --version` prints the version of `onl` without asking the service.

### Fixed
- A domain rule on an address several sites share tells them apart by the site name again in Chrome, Edge and Firefox. Those browsers put a dummy encrypted-hello extension in every connection, and that made the app fall back to every name the lookup gave, so a block on `gist.github.com` also cut `github.com`.
- The half-minute check that closes blocked connections waits for a connection's site name on a shared address, as its packets do, so it doesn't close a connection to another site there.
- HTTP/3 connections keep their site name when the browser sends the rest of its hello after the server's first reply.
- If the packet engine gets stuck again after a pause and resume, the app and `onl status` say so. Before, a second stall of the same part of the engine went unreported.
- A data cap keeps its use across a restart on a clock that's ahead, as on a PC that also runs Linux and keeps the hardware clock in UTC. The new period starts, and once the clock is put right the old period comes back with what it had used. A restart on a clock that's behind, as the same PC has east of Greenwich, carries on with the period it was in instead of starting the cap over.
- A flow's first packet, held until the app behind it is known, no longer leaves after the packets that follow it.
- Importing rules from a file no longer carries the file's publisher organization, which could confirm a publisher's new name that the PC never checked. A rule brought back over itself, as in a restore, keeps the one it had.
- A blocked app's first attempt to connect is now stopped in most cases even while WSL or a VM opens hundreds of connections a second. The engine learns which app opened a connection from Windows' report of the connect, which normally comes before its first packet, instead of waiting for the next look at the connection tables.
- Stopping the service from Services or with `sc stop OpenNetLimit` takes the WinDivert driver out of memory too, as **Pause for games** does, including after the packet engine stopped on errors. Before, it stayed loaded until the next restart. When Windows itself is shutting down the service leaves that to Windows, so a restart takes no longer. While another program still has WinDivert open the driver stays loaded, so an update doesn't leave that program, or the updated service, unable to open it.
- A domain rule on an address several sites share goes by the site name in the connection when the browser has secure DNS on and another program last looked that address up for a different site. Before, the browser's dummy encrypted-hello extension made the rule go by the other program's names, so it could miss its site or catch the wrong one.

### Changed
- THIRD-PARTY-NOTICES.txt listed the Native.WinDivert package as MIT. It's published under WinDivert's own LGPL-3.0 or GPL-2.0 license, which the notice now says.

## 1.4.0 (2027-01-01)

### Added
- When a publisher rule's program is now signed under another name by the same organization, as Windows Defender went from "Microsoft Windows Publisher" to "Microsoft Windows", **Rules** and `onl rules explain` show the new name and **Update publisher** moves the rule to it. A rule made before this version can't tell whether it's the same organization, so it says the change is unconfirmed. Until you update it, the rule still matches only the old name
- `onl diagnose` says whether the Windows Driver Policy is blocking drivers that don't meet its signing rules, only recording them, or not active, as Windows itself reports it. Windows tells only an administrator, so from a terminal that isn't elevated it prints a note instead
- If the packet engine gets stuck on one batch of packets for 3 seconds, the PC's traffic goes past it unfiltered instead of waiting, and the app and `onl status` say so. The engine starts again once it's back. If it gets stuck a second time it stays off until the service restarts
- Pause can last 15 minutes or an hour and then resume by itself. Pick it from the menu on **Pause**, or use `onl pause --for 15m` or `forMinutes` in the API. The status line says when it ends, and a restart before then resumes as any pause does. Setting the PC's clock doesn't stretch or shorten it
- Data caps can be typed in MB or GB, which count in thousands as phone plans bill, or in MiB or GiB, with a decimal point or comma. The Rules list shows use in the cap's own unit, and a cap you leave alone keeps its exact value. Switching only the unit, say 10 GB to 10 GiB, changes the cap to match
- While the service runs, the app warns when it won't start with Windows, so limits would stop after a restart, and **Start with Windows** sets it back in one administrator prompt. `onl status` prints the same note
- The app and setup come in Korean, translated by [zent1216](https://github.com/zent1216). A Korean Windows starts in it, and **Language** in **Settings** switches to it anywhere else

### Changed
- OpenNetLimit looks for the driver file WinDivert names for the processor, `WinDivertARM64.sys` on ARM64 PCs, ready for WinDivert's first ARM64 release
- Ask's offer for an updater that runs from a temp folder covers only that program, by its file name, instead of everything its publisher runs there
- **Add current network**, **Treat this network as metered** and `onl metered add` take only the network your traffic goes out on, not a VPN or a Hyper-V switch beside it, and ask which one when several carry it. Rules, the metered list and profiles go by that network too, so a hotspot that's connected beside Ethernet without carrying anything no longer makes the PC metered, turns on its rules or switches the profile. Of two networks with a gateway, the one Windows sends traffic over by route metric is the one in use. The status has them as `inUseNames`

### Security
- The local API answers only requests addressed to it by its own name (127.0.0.1, localhost, [::1] or the address it was set up on), so a web page can't reach it by pointing its own name at this PC. Anything else gets 421 with nothing in it
- The local REST API can be turned off with `onl api off` or in **Settings**, and it stays off after restarts. The app and `onl` keep working over the local pipe, and `onl api on` starts it again without a restart
- The charts' drawing library, SkiaSharp, is now 4.159.0, with the current libpng and libexpat. The 3.119 line it replaces gets no more fixes
- When a service named OpenNetLimit already runs another program's file, setup and `Install-Service.ps1` stop and name that file instead of pointing the service at OpenNetLimit. Uninstalling leaves such a service alone

### Fixed
- With Windows Administrator Protection on, **Restart as administrator** opens in your language and theme with your preferences instead of the defaults and the setup wizard, and turning start-at-sign-in on or off there changes your own sign-in. Setup's **Start minimized at sign-in** works there too, for a new install and an in-app update. It used to go into the hidden account Windows elevates to, so the app never started at your sign-in
- A setup backup whose Ask mode or auto-pause section doesn't say whether it's on, or has a field the app doesn't know, is refused instead of changing your protection without saying so
- A rule profile named `pc-limit` can be deleted. The API answered with an error, and `onl` stopped
- Turning Ask mode on, by hand or for a metered connection, no longer cuts connections that are already open, so a remote desktop session keeps going. An app's next new connection still asks
- With **Follow the line's speed** on and only uploads limited, a big download no longer drags the upload limit down to its floor
- A domain rule goes by the name a connection gives when several sites share one address, as many do behind a CDN. A connection with Encrypted Client Hello keeps the name its lookup gave, since the name it sends can be its provider's (Cloudflare's is `cloudflare-ech.com`)
- A domain rule now goes by the name an HTTP/3 (QUIC) connection asks for in its first packets, as it already did over TCP. A browser with secure DNS on, or a site on an address it shares with others, no longer slips past a domain rule or gets caught by another site's rule by switching to HTTP/3
- A domain rule on an alias (CNAME), like `gist.github.com`, no longer covers the site the alias points to or the other sites on its address. A block there lets the connection open and stops it once the connection names its site
- A data cap doesn't start over because the PC's clock was set ahead for a moment. If the clock stays ahead long enough to start a new period, putting it right takes that period back to the real one, keeping its use, so it no longer runs on for months
- An Ask prompt goes away once no copy of its program is running, instead of waiting up to 30 minutes ahead of prompts for programs that are still trying. The program asks again the next time it connects
- A domain rule keeps matching an app that connects again from its own DNS cache after the lookup's TTL ran out. Many CDN answers last a minute or less, so a looked-up name now counts for an hour unless a newer lookup replaces it, and an HTTPS connection then goes by the name it sends
- A program that gets the process ID of a launcher's short-lived helper no longer picks up the launcher's rule
- A blocked app, or one Ask mode is holding, no longer gets its first UDP datagram or connection attempt out before OpenNetLimit knows whose it is. A new connection's first packet waits up to 50 ms for that, and one nothing owns, like what WSL or a VM sends through Windows' NAT, then goes on as before
- A packet on a socket two programs share, or on one whose program closed since the last look, no longer counts as that program's
- A launcher's data cap keeps what a helper it started had used once that helper gets a rule of its own, even after the helper closes. It used to drop out of the cap
- When the service is set to start by hand or turned off, the status strip says so, and **Start service** sets it back to start with Windows in the same administrator prompt
- **Restore** in Settings says when a file is larger than the 1 MB the service can restore, before reading it, instead of reporting a lost connection
- Switching a limit off and on again no longer lets a burst out ahead of the packets still waiting behind it
- `PUT /api/v1/profiles/triggers` without a profile name answers 404 instead of failing, and `onl` no longer stops on it
- `onl restore` says a setup file is too big for a restore, and gives the limit, instead of calling it an import file

## 1.3.1 (2026-12-25)

### Added
- Messages like "limit set" or "deleted the rule" come up beside the tabs, with an **Undo** button when there's something to undo. They leave by themselves unless it's an error or there's still an undo to use, and the page never moves under your pointer
- The live chart always covers a full minute with the newest second at the right edge, and both charts step in round numbers. An empty chart or list says what goes there, and one that's loading shows it's loading
- The rule form is short until you need more of it. Schedule, networks, data cap, connections and grouping are sections that say what's set in them while they're closed, and saving with a mistake in one opens it
- The Rules tab says why a rule that's turned on isn't doing anything right now. It's waiting for its hours, it's for another network, or another rule decides first. `onl rules explain --process <name>` answers the same for one program
- Every box for a speed takes `20 Mbps` or `2.5 MB/s` as well as a plain number, and so do `--download` and `--upload` in `onl`. While you type, the dialogs show the speed in the other unit, so megabits don't get mistaken for megabytes
- Boxes for a speed take Kbps when Settings shows speeds in bits per second, and a limit you leave alone keeps its exact value
- The app and `onl status` tell you when Windows records that its driver policy would block the WinDivert driver. Your limits keep working while it only records, and the notice says which PCs can end up refusing the driver and links to what you can do. The status has the time as `driverBlockWarnedAt`
- `onl virustotal-key set` saves your VirusTotal key where only the service can read it, and `onl virustotal-key clear` removes it. The service uses the change right away, and Settings shows whether a key is saved
- The uninstaller has a box, **Also remove my rules, history and saved keys**. Leave it unchecked and they stay, and the last window says where. `onl data remove` does the same from an Administrator terminal
- A monthly data cap can start over on your plan's billing day instead of the 1st. Pick it under **Resets on day** in the rule form. Days 29 to 31 mean the last day of a shorter month
- The Rules tab says **Program not found** for a rule whose program was uninstalled or moved, and **Remove missing** deletes all of those at once, with one Undo. `onl rules missing` and `onl rules remove --missing` do the same
- A rule can take port ranges and lists, like `27015-27050` or `80, 443, 8000-8100`, in the rule form, `onl`, the API and rules.json
- Settings and `onl history` choose how long traffic history is kept. Hour-by-hour detail can stay for 30 to 365 days, and daily totals for anywhere from 90 days to forever. The History tab can look back 90 days and 12 months. Nothing changes until you pick something, and keeping less can be undone until the next cleanup
- The README has a guide for translating the app and its setup
- When the service isn't running, the strip under the header has a **Start service** button. It asks for administrator rights, starts the service and says how it went, with Windows' own reason if the start is refused
- An app can be left out of the whole-PC limit, so a call or a game keeps its full speed while everything else shares the cap. It's **Leave out of the whole-PC limit** in the row's right-click menu and the rule form, and `--skip-pc-limit` in `onl`. The app's own limit still holds and its traffic still counts toward data caps. The Whole-PC card says how many apps are left out
- A rule can cover all of an app's traffic, internet traffic only or the local network only. A backup app can be slow to the cloud and still copy to a NAS at full speed. Pick it at the top of **Connections** in the rule form, or use `--scope` in `onl`. All traffic stays the default
- The app can install an update. When a newer version is out, **Update** downloads the setup from this project's GitHub release, compares its SHA-256 with the one GitHub lists for the file, and starts it. A file that doesn't match, an older version or any other address is refused. `onl update` checks and `onl update install` does the same from a terminal. Nothing downloads until you ask, and `OPENNETLIMIT_NO_UPDATE_CHECK=1` still turns all of it off
- When an app stays more than 25% over its limit for 10 seconds, its row says **Over its limit** with the speed it's really getting. `onl status` and the file from `onl diagnose` list the last 20 times that happened, with the rule and the network adapter
- The Rules tab has a filter box. Type part of a program, group, profile or state and the list narrows to match, with a count like "12 of 80" beside the box
- The tray icon's tooltip shows the PC's current download and upload speed beside the count of active limits, in your units and language
- **Also ask on metered connections** turns Ask mode on by itself when the connection becomes metered, like a phone hotspot, and puts it back the way it was when that ends. Apps you allowed stay allowed, and the status bar says why Ask mode is on. It's off until you turn it on, and `onl ask metered on` does the same
- Each app in the list shows its own icon, which is quicker to spot than a process name. The idea comes from the [OpenNetLimit-ZH](https://github.com/linbei45545-stack/OpenNetLimit-ZH) fork
- Settings has a text size of 100%, 115%, 130% or 150%. Until you pick one, the app starts from the text size set in Windows' Accessibility settings. Every window and dialog grows with it (#8)
- The Data cap column says whether a cap will last. Once a fifth of its period has gone by, it shows the day the cap would run out at the pace so far, or that it will last. `GET /api/v1/quotas` has the same as `willLast` and `runsOutAt`
- **Limit Windows downloads** on the Rules tab puts one speed on Windows Update, Delivery Optimization, BITS, the Microsoft Store and OneDrive in one go. Services that aren't installed are skipped and named. The rules share a group, and the new **Turn off group** switches every rule in a group off at once
- **Suggest** in the whole-PC limit window fills in 90% of the highest speed this PC has reached, taken from the traffic history. **Check round trip** times a ping with the line quiet and again during a download of yours, so you can see whether a limit will help calls and games. It pings 1.1.1.1 only when you start it. From the command line it's `onl pc-limit suggest` and `onl pc-limit check`, and the API has `GET /api/v1/pc-limit/suggestion`
- The Rules tab shows how many connections each rule has decided and when the last one was, so a rule that never matches stands out. `GET /api/v1/rules` has the same
- A profile can switch on by itself. Give it programs and network names, such as a game or the office Wi-Fi, and it's active while one of them is running or connected. The earlier profile comes back afterwards. A profile you pick by hand stays until you choose **Automatic**, and the status bar says what chose the current one. From the command line it's `onl profile when` and `onl profile automatic`
- A rule can cover the programs its program starts, so a limit on a game launcher also holds the helpers it downloads with, even after the launcher closes. Turn on **Include programs it starts** in the rule form, or use `onl rules add --include-children`. The app list and `onl rules explain` say when an app follows the rule of the program that started it
- A domain rule that has matched nothing says so in the Rules tab when its app opens connections without a name, and explains that a browser with secure DNS on looks names up privately. The rule form and the README say the same, and listed rules carry the count as `unnamedConnections`
- The Ask window starts on the duration you picked last time, and remembers it after a restart
- A rule can carry a note of up to 500 characters, set in the rule form, with `onl rules add --note` or through the API. The Rules tab shows it in its own column while any rule has one, the filter box searches it, and it goes through export and import. `onl diagnose` always leaves it out
- The speeds at the top of the window are the internet's, with the local network's part under each, and the History tab says how much of a range was internet use and how much stayed on the local network. `GET /api/v1/snapshot`, the stats replies and both CSV exports carry the parts too, at the end of each CSV row. History recorded before this update isn't split
- You can name networks that count as metered, for a wired line or a shared hotspot that Windows doesn't mark. While the PC is on one, metered rules and Ask on metered treat the connection as metered. Settings has **Treat this network as metered** and the list, `onl metered` and the API change it too, and the status bar and `onl status` say when it's your own choice
- Right-click an app and pick **Pin to top** to keep it above the rest of the list, with a small mark on its row. The list also remembers the column you sorted by after a restart
- The rule form names the running programs a path or a pattern like `C:\Games\*` matches, or says that none do, so a typo shows before you save
- A profile can carry its own whole-PC limit. It replaces the usual one while that profile is on, and the usual one comes back when a profile without its own takes over. The Set limit window says which of the two it's changing
- `onl status` and `onl diagnose` say when Killer's network tool, Dell SmartByte, Lenovo Vantage or cFosSpeed is running, since those can hold apps back whatever OpenNetLimit is set to, and where to turn it off
- A rule can hold in more than one stretch of the day, such as 08:00 to 12:00 and 13:00 to 17:00. **Add hours** in the rule form adds one, and `onl rules add` takes `--hours` once per stretch plus `--days`
- When a signed program runs from a temp folder, the Ask window can make your answer cover anything the same publisher runs from there, so an updater that unpacks to a new folder every time doesn't ask again. An unsigned program, or one signed by someone else, is still asked about
- A domain rule now holds for a browser that has secure DNS on. When no lookup named a connection, the rule goes by the site name an HTTPS connection starts with. It works over TCP only, so QUIC (HTTP/3) and sites with Encrypted Client Hello still need secure DNS off
- Settings can save your whole setup to one file and bring it back, on this PC or another. That covers rules, alerts, profiles, the whole-PC limit, auto-pause, Ask mode and metered networks. Keys, webhook addresses and history stay out of it. Restoring checks the whole file before it changes anything, and **Undo** puts things back. `onl backup` and `onl restore` do the same, and `onl restore --preview` says what would change
- **Follow the line's speed** in the Set limit window (or `onl pc-limit set --follow-line`) lets the whole-PC limit come down when a line like LTE or Starlink slows and climb back when it recovers, never past what you set or under a fifth of it. It's off by default. While it's on, the service sends small pings to 1.1.1.1 to notice
- **Speeds on top** in the tray menu (or a box in Settings) opens a small window with the download and upload speeds that stays above other windows. It doesn't take focus, follows the theme and units, opens where you last dragged it and comes back at the next start if you left it open

### Changed
- The whole app got a redesign pass in both dark and light. Every dialog is laid out the same way from its header down to its buttons. Labels are shorter, and speeds and sizes line up so you can compare them at a glance
- Text and controls have more contrast in both themes. The app follows Windows contrast themes, down to the highlighted menu item, and turning off animations in Windows turns them off here too
- An app's processes share its limit. A browser with four processes downloading could use four times its limit, get past a data cap's slowdown the same way, and take four shares of the whole-PC limit. If you want it the old way for a rule, turn on **Give each process the whole limit** in its form, or use `--each-process`. Programs that only run other apps, like Java, Python, Node.js, .NET, PowerShell and WebView2, are the exception. Each of their processes gets the limit to itself, since two of them are usually two unrelated apps
- Connections under one limit take turns. A page opens quickly while the same browser downloads something big. It used to wait behind everything the download had lined up, for as long as two seconds. The same goes for the apps in a WSL or virtual machine under the whole-PC limit
- The live chart stays put when a warning shows above the tabs. It used to disappear to make room (#8)
- `onl` uses everything you type or stops with an error. A mistyped `--port`, or an `--ip` with nothing after it, used to be dropped, which left a rule on all of the app's traffic. An unknown command ends in exit code 1, and `onl help` in 0
- A rule for certain hours that run past midnight belongs to the day it starts on. Friday from 22:00 to 06:00 now covers early Saturday, where before it covered early Friday
- The Rules tab says **Expired** for a rule whose time has run out. Turning it on again clears its end time
- Changing a limit or answering Ask mode again after a temporary one ran out uses that rule again, so the list doesn't fill up with dead ones
- `onl api-key set` turns down a key typed on the command line, where other programs can read it. It used to ignore it
- A webhook with a plain `http://` address is refused, and the service log says which one. Give it an `https://` address
- The driver notes list what Defender, Malwarebytes and Bitdefender call the driver, as far as that's known, and the one file to allow
- The Applications list shows one row per app. A browser's processes share a row with their speeds added up and one pair of limit boxes, and opening the row lists each process with its own speeds. Processes that keep a limit to themselves still get rows of their own. That means any process under a rule that gives each process the whole limit, plus Java, Node.js and the other programs that only run other apps
- Blocking an app closes the connections it already has open, so it notices right away. It used to sit on dead connections until its own timeout and could look frozen. A data cap that runs out and blocks does the same. **Close** on a connection row ends just that one, and so do `onl connections close` and the API. Pausing the engine or removing a rule closes nothing
- A limited download runs smoother. A limit used to let a connection line up a second or two of packets before dropping any, so the sender noticed late, backed off hard, and the speed went up and down. Now a packet that has waited too long is dropped from the front of its connection's line, and nothing waits more than 400 ms
- For Java, Python, .NET and the other programs that only run other apps, **Give each process the whole limit** shows ticked and can't be changed, with a line that says why. Each of their processes always got the whole limit, and the box could still be unticked. The Rules tab shows the same note it shows for other rules like that
- The download is a little over half the size it was, and OpenNetLimit takes 185 MB on disk where 1.3.0 took 341 MB. The app, `onl` and the service now share one copy of .NET in the install folder. If you made an antivirus exclusion by path for `WinDivert64.sys` in the `service` folder, it needs the new path
- The download carries the license of every component it ships, in a `licenses` folder, and `THIRD-PARTY-NOTICES.txt` now credits all of them: .NET, SkiaSharp and HarfBuzzSharp, Skia and HarfBuzz, LiveCharts2, OpenTK, SQLite and SQLitePCLRaw, beside WinDivert
- Theme and Language moved from the status bar into **Settings**, under **Display**, and the daily update check moved there too as **Check for new versions**. Each language is listed by its own name, and the choices take effect when you select **Save**. The Language button used to step to the next language on each press
- The whole-PC limit counts each packet at its size on the wire, headers included, and a download's ACKs count against the upload limit (up to three quarters of it). Calls, games and fast downloads no longer push a slow line past the limit. App limits, data caps and the speeds shown still count the data alone
- Settings is wider, with a list of its sections down the left that jumps to each one and follows along as you scroll. It opens on a **Display** card with the theme, language, speed units, text size and small speed window together, and **Back up**, **Restore** and **Treat this network as metered** are full-size buttons now
- The Rules tab keeps Add, Edit, Turn off and Delete in its toolbar, with Import, Export and Refresh in a **More** menu. The three icon buttons beside the profile list became one menu that names each action
- Settings says "Not known" for how long traffic history is kept when the service isn't there, instead of showing two empty boxes
- The first-run welcome page lists what OpenNetLimit can do, with an icon beside each one
- The limit dialogs say **Set limit** on their main button, a new rule or alert says **Add rule** or **Add alert**, and opening the limit on an app that already has one is titled "Change the limit"
- An empty limit box in the app list says "No limit" on the row you point at, pick or type in, so a long list doesn't repeat it on every row
- The Applications list names each app the way Windows does, so `msedge` shows as "Microsoft Edge". The process name is in the tooltip and search still finds it, and pinned apps stay pinned
- The first-run setup checks this PC on its **What it needs** page. It shows whether the window has administrator rights and whether the service is installed and running, and it offers **Start service** for a stopped one, or **Install service** when you run the ZIP
- While the service isn't answering, the Download, Upload and Active apps cards say "Unknown" like the whole-PC card, where they used to show zeros that looked like a real reading
- The Rules tab shows a two-way limit and a weekday schedule in full at the default window size, and the app list gives long names like `svchost (Dnscache, NlaSvc)` more room
- **History** draws a bar beside each app's share of the traffic
- The profile dialogs keep their fields in cards like the other dialogs, and the status bar's update notice reads as a link to the release notes, so **Update** is the one button there

### Security
- Only administrators can change the files in `%ProgramData%\OpenNetLimit`. Any user of the PC could leave rules or an API key there before the service made its own, and the service trusted them. It now renames what another account left there to end in `.untrusted`, and never uses a file it can't rename. Webhook manifests in `plugins` and country databases (`.mmdb`) stay, since those are yours to add
- `Install-Service.ps1` copies the service to `C:\Program Files\OpenNetLimit Service` and runs it from there. It ran from wherever you unpacked the ZIP, where another program could replace a file that Windows starts with full rights. If you installed from the ZIP, run the new script once to move it. The setup exe already used a protected folder
- The service closes connections to its local pipe that come from another PC
- The diagnostics file leaves app names and paths out of the event log and error text too, unless you add `--include-apps`
- The app and `onl` check that the service's pipe really belongs to the service before they send anything. While the service was stopped, another program could take its name and get what was meant for it, a new API key included. Now it gets nothing, and the app says which program it is
- Setup locks a new install folder so only administrators can change what's in it, and refuses a folder with files that other accounts can change. On a data drive, anyone with an account on the PC could swap a file the service runs with full rights. `Install-Service.ps1` refuses to install from such a folder too
- Webhook addresses stay private. The API and the pipe show only the scheme and host, and only administrators and the system can read the `plugins` folder
- A VirusTotal key in `OPENNETLIMIT_VIRUSTOTAL_API_KEY` still works, but every account on the PC can read it there. The service's log and `onl diagnose` now say so
- Asking which rule decides for a program can no longer make the service check the signatures of files that aren't running. Names and paths over 1024 characters are refused
- `onl` checks who holds the service's local port before it sends an API key. While the service was stopped, another program could listen on `127.0.0.1:47719` and get the key. The service now reserves its address with Windows for the system account and administrators, and `onl` sends a key only there. Anything else gets no key and is named in the error. If you reach the API through an SSH tunnel, set `OPENNETLIMIT_API_TUNNEL=1`
- Setup and `Install-Service.ps1` check the folders above the install folder too. An account that can rename or replace one of them could swap the whole install folder while the service is stopped, so both refuse and say which folder and which account. `C:\Program Files` and a new folder on a data drive still work
- The diagnostics file hides every account on the PC, each one's `DOMAIN\name` and profile folder, where it only hid the PC's name and whoever made the file. People post these files in public issues
- The charts' drawing library, SkiaSharp, is now 3.119.4, which carries newer copies of libexpat and libpng
- `onl diagnose` takes a work or school account's ID out of the bundle too, and the warning about a rules file it couldn't read no longer carries the raw error text

### Fixed
- A silent update no longer stops halfway when the app is open in another Windows session, which is what happens when a deployment tool installs as SYSTEM while someone's signed in. Setup left the service missing. It now closes the app wherever it's open before replacing files, and uninstalling does the same
- The Rules tab's Name column is wide enough for the name a timed rule gets, like "steam (1 hour)", which used to end in "..."
- **Set limit** opens with the limit the app has, a rule on its folder included. It opened at 0 and 0, so changing the download took the upload limit off
- Typing in one limit box in the app list leaves the other one alone. The other box can show a speed from a used-up data cap, and that speed got saved as the app's limit
- The **Undo** for a deleted rule comes back after another message covered it
- **Restart as administrator** keeps a running "When transfer finishes" watch, and the watch doesn't take a paused engine or a PC that slept for a finished download
- A double-click on **Allow** in the Ask window could answer for the next app in line as well
- Ask mode doesn't ask about an app that has a rule for its publisher while the app's signature is still being checked
- Changing the priority of an app under a rule for one network or profile keeps the new rule on that network or profile
- Limiting several apps at once includes the ones that closed while the dialog was open
- The window comes back from the tray maximized if that's how you left it
- A limit holds from its first moment. A new one let a full second of traffic through at top speed, and so did one that sat unused for a second, so downloads jumped up and then stalled
- A limited app whose upload is backed up doesn't lose downloads anymore
- A download doesn't stumble when you change or remove its limit halfway. New packets could pass the ones still waiting, which made the other side send some of them again
- Packets a limit drops aren't counted. The app sends them again, so totals and data caps ran ahead of what really went through
- A rule on a domain holds for as long as the connection is in use, and still holds after a pause. It could stop applying to a long download once the name lookup got old
- The list of open connections drops ones that have ended, and is empty when the engine stops
- If the engine hits an error it can't get past, traffic goes through unlimited. It could cut the PC off instead
- A path like `C:\Games*` or `*steam*` covers the folders below it too
- A data cap on a publisher keeps its count when the app updates itself into a new folder
- A rule can't be saved with a protocol, domain, country, action or other value that could never apply. It used to be accepted and do nothing
- `activeFrom` and `activeUntil` with a time zone offset mean that moment. The offset was ignored
- An alert needs a speed above 0, and saving one that was deleted somewhere else doesn't bring it back
- The **History** tab works on a PC whose Windows format counts years differently, like Thai, Saudi or Persian. History already recorded there moves to its real dates
- Settings says when the country database couldn't be loaded. It said GeoIP was off. The rule form tells you when a rule on countries won't apply to anything because GeoIP isn't working
- A change that couldn't be saved to disk says so, since a restart would lose it. The app names the file where the "saved" message goes, `onl` prints a warning and exits with code 2, and REST and pipe replies carry it as `notSaved`. The newest problem stays above the tabs until a later save works, including when traffic history or data cap use can't be written
- A name that can't be a program is pointed out in the auto-pause list instead of vanishing from it, and changing the list through the API doesn't turn auto-pause back on
- Installing, updating or removing OpenNetLimit doesn't stop a WinDivert driver that another program loaded. After that, OpenNetLimit couldn't start until the other program closed
- When Windows blocks the driver, the error names the policy that did it, whether that's the Windows Driver Policy, the vulnerable driver blocklist, Smart App Control or your company's own. If Windows didn't log a reason, it says so and points at antivirus. `onl diagnose` includes those events, and the driver guide lists the right hashes for App Control
- Opening a row in the app list shows that app's connections. The row opened, but nothing appeared in it (#5)
- Screen readers read out messages, errors in dialogs, the paused state and empty lists as they appear
- Some Spanish labels and buttons were cut off, and numbers didn't use your language's separators everywhere
- When the app isn't running as administrator, the right-click menus on the app list, rules and alerts now start with **Restart as administrator**. Every item in them used to be grayed out, with the reason only in a tooltip (#9)
- Divider lines in right-click menus run the full width in the theme's color. They were bright white and started partway across
- Speeds don't jump up for a moment when the PC is busy
- Rules for a network or a metered connection keep up with changes on Windows Server
- `onl selftest` doesn't fail just because the PC is busy
- When a limit's queue was full, packets that were dropped still used up the limit and counted as traffic, so apps could run slower than their limit
- A connection could hang if a process using it exited just as one of its packets was being sent
- When a data cap is used up, the Rules tab, `onl rules explain` and the API name the rule whose cap blocks or slows the app, and the speed it's down to. They named the first rule in the list
- When Windows refuses the driver, the error no longer blames an event about another program's copy of WinDivert. If it isn't certain which copy an event is about, it says so. A slow or stuck event log can't hold up the error for more than two seconds
- Speed boxes refuse what isn't clearly a speed. `5 b` became 5 bytes a second, and `1.500 KB/s` could mean 1.5 or 1500 depending on the language. `onl` asks whether `20mb` means bits or bytes instead of guessing
- When another program holds the service's pipe name at start, the service says so in its log and keeps trying until the name is free
- A program on this PC that keeps sending a wrong API key no longer locks out the right one. Wrong keys still get `429`, and callers on other PCs are locked out as before
- Traffic the service couldn't write to the history, because the disk was full or the file was in use, is kept and saved with the next write that works, in the hour it moved. If that goes on for days, `onl status` says which hours were lost
- If the traffic history can't be opened when the service starts, the service keeps trying and picks it up within a minute of the file opening. History used to stay off until a restart. Traffic counted while the file was shut isn't lost
- `onl rules explain` and the Rules tab say when the engine is paused. They named the rule that decides while nothing was being limited. Now they say nothing is limited until the engine resumes, and which rule would decide then
- Address renewals (DHCP and DHCPv6) no longer pass through the service's packet handling, where a lost one could leave a PC unable to renew its address while limits were on
- A blocked app's new connections are refused at once. They used to hang for about 20 seconds before the app gave up
- Traffic between two programs on the same PC no longer adds to an app's totals, the history or a data cap. The live speed still shows it
- A data cap on a rule with hours stands still outside those hours, and a cap on an **Internet only** or **Local only** rule counts just that side of the network. A cap on a rule for a port, protocol, address, domain or country still counts all of the app's traffic
- With a VPN on, the PC's totals and the history count each byte once. They used to count the app's traffic and then the VPN program carrying it. The app's row and the VPN program's row each still show what went through them, and history from before this update keeps what it had
- Traffic on the DHCP ports that isn't the address handshake itself is now limited, blocked and counted like anything else. Before, everything on UDP 67, 68, 546 and 547 went past untouched
- A UDP datagram too large for one packet now counts against its app's limit in full. Only its first part did before, so an app receiving 8 KB datagrams got far more than its limit
- Programs that have just closed no longer stay in the list of running programs
- A connection's totals no longer miss a packet that was waiting for its limit when the connection closed or its program was looked up again
- A NAS or another PC on your own network, reached over its public IPv6 address, now counts as local. It was taken for the internet, so the whole-PC limit, **Internet only** rules and their caps held it back and the internet and local split showed it on the wrong side. VPN and tunnel adapters are left out, so the far side of a VPN still counts as the internet
- **Include programs it starts** now also covers a program started through a helper that exits at once, such as a launcher that runs a script host. It used to miss anything whose starter was gone within half a second
- The History tab, `onl stats` and **Suggest** no longer hang while another program has the history file open. A read used to wait behind a save that was itself waiting. If the file is locked even for reading, you get the reason within a second instead of no answer
- When a data cap's reset day moves later, its use is recounted only from the hours its rule's schedule has it on, so a cap on an 08:00 to midnight rule no longer takes back traffic from the night
- Answering an Ask prompt now also clears the other waiting prompts its new rule covers, such as a publisher's other updaters. They used to wait until answered or for 30 minutes, and answering one added a second rule
- The app's **Diagnostics file** button now ends its message with the same cautions `onl diagnose` prints, such as another traffic shaper that's running. Only the command line showed them before
- In Spanish and Chinese, the message after the **Diagnostics file** button now gives its cautions, and says which parts couldn't be read, in that language instead of in English
- The speed boxes in the app list are wider, so a gigabit limit in Kbps or a typed "20 Mbps" no longer runs past the edge
- The connection log shows a connection held by Ask mode in the app's language, and a search in that language finds it. Spanish and Chinese users saw "Ask mode" in English in the Rule column
- In Chinese, lists the app builds itself, like a rule's days or the services a svchost runs, use the Chinese list comma (、) instead of an English comma
- The power watch's "enter a speed" message names its top speed as 1 GB/s (or 8.5 Gbps) instead of a seven-digit number
- In Chinese, messages made of two or more sentences, like the **Limit Windows downloads** result, no longer put a space after each 。
- Settings no longer shows anti-cheat auto-pause as turned on when the service isn't running and the real setting can't be read

## 1.2.0 (2026-12-21)

### Added
- **When transfer finishes…** on an app's right-click menu puts the PC to sleep, hibernates it or shuts it down once that app's transfer stays below a speed you set for as many minutes as you set. It waits for real traffic before it starts watching. A banner at the top counts down with Edit and Cancel, and the window comes back from the tray for the last 60 seconds.
- Rules on a site's name hold even when an app uses DNS over HTTPS. The service reads Windows' own DNS client events, so it learns names that never cross the network as plain DNS, aliases included. It still reads plain DNS packets too, and carries on with those alone if Windows has no event session to spare. `OPENNETLIMIT_ETW_DNS=0` turns the events off.
- Rule profiles. Keep sets of rules under names like Gaming or Work beside Default, and switch from the header, the tray menu, `onl profile use` or the API (`/api/v1/profiles`). The rule form and `onl rules add --profile` put a rule in a profile. A switch takes effect right away, data caps included.
- Wildcards for folders that change with every version, like `...\Discord\app-*\Discord.exe`. A `*` stays within one folder level. A rule can also require the program's verified publisher (`--publisher` in `onl`), and Ask mode and the rule form suggest a wildcard for you.
- Auto-pause for anti-cheat games. List the games or anti-cheat programs in Settings, `onl auto-pause` or `/api/v1/auto-pause`. When one starts, the engine pauses and unloads the driver, and the tray and status bar name the program that did it. It resumes once all of them have closed, unless you chose to stay paused.
- Countries can be looked up offline from a MaxMind or DB-IP Country Lite database (`.mmdb`). Point `OPENNETLIMIT_GEOIP_DB` at one, or put `dbip-country-lite.mmdb` in `%ProgramData%\OpenNetLimit\`. Lookups then never leave the PC, and the file is used ahead of `freeipapi.com`.
- A **Settings** window, opened from the header. It switches speeds between bytes (`KB/s`, `MB/s`) and bits (`Kbps`, `Mbps`) everywhere they show, and holds the tray and startup choices. It also shows how VirusTotal, GeoIP, the API key and history retention are set up, with no secrets on screen.
- A **Connection Log** tab lists recent connections that were blocked, held waiting or let through, with the time, the app, where it went, what happened and which rule decided. Filter it by All, Blocked or Waiting, search it, copy it or clear it.
- The History tab has a **Top applications** table you can sort by download, upload, total or share, and it follows the 24 hour, 7 day and 30 day buttons. When the app list is empty it says why, like a missing service or a filter that matches nothing, and screen readers name the History tab's app picker.
- Setup speaks English, Spanish and Simplified Chinese, and has two optional tasks. One adds `onl` to the system `PATH`, and the other starts the app minimized in the tray at sign-in.
- Limits that expire. Pick 15 minutes, 1 hour, 4 hours, 24 hours or Forever in Set limit, the rule form or an Ask prompt, or use `onl rules add --duration`.
- The rule form has a **Connection filters** section that folds away, for a remote address or range, a port, a protocol, a domain and countries. `onl rules add` takes `--domain` and `--country`.
- The tray menu can make closing the window send it to the tray, and start the app minimized at sign-in (`--minimized` does it from the command line). Exiting while Ask mode is on asks first. The read-only window has a **Restart as Administrator** button, and the header has **Pause** and **Resume**.
- Simplified Chinese. The language button goes English, Spanish, Chinese, and a PC set to Chinese (China or Singapore) opens in it. Translated by @yinwenhao1995 (#7)
- The app list works without menus now. Each row has download and upload boxes you type a limit into (Enter saves it, Escape puts it back, empty means no limit), a Priority picker and a Block button. Blocking keeps the app's limit for when you unblock it, and a blocked app's row says Blocked instead of showing a limit. When a wider rule, like one on the app's folder, is the one in force, the change goes on a rule of the app's own placed ahead of it, so it takes effect. A svchost row sends you to the right-click menu, since a limit there goes on one of its services
- Expand a row in the app list to see the connections that app has open right now, with the protocol, where each one goes (by name when the PC looked one up) and how fast it's moving each way. `onl connections open --pid 1234` and `GET /api/v1/connections/open` list them too
- Traffic priority. When the whole-PC limit is full, apps split it by priority. High gets four times the share of Normal, and Normal four times the share of Low. An app using less than its share still gets everything it asks for. Pick it in the app list or the rule editor, or use `onl rules add --priority High` and `trafficPriority` in the API. An Allow rule can carry a priority, so an app can get a bigger share without a limit of its own
- Ask mode. Check **Ask before new apps connect** (or run `onl ask on`) and an app no rule names stays offline until you answer. A window in the corner of the screen shows where it tried to go and offers Allow, Allow once, Block, or Allow with a speed limit. Every answer but Allow once saves a rule. Windows' own programs, svchost, OpenNetLimit and traffic that stays on the PC are never held, and a prompt nobody answers goes away after 30 minutes. `onl ask`, `onl ask answer` and `/api/v1/ask` do the same from scripts. Turning it on or off and answering need the API key or the app running as administrator
- The snapshot in the API marks a process cut off by a rule with `isBlocked`, and shows its `trafficPriority`
- A search box and an **Active only** switch on the app list. Search goes by app or service name, and Active only hides apps that haven't moved data in the last few seconds
- `onl diagnose` saves a zip to attach to a bug report, with the service and driver state, the Windows build, whether Memory Integrity is on, your antivirus, the WinDivert files' hashes, the service's recent warnings and errors, what the last `onl selftest` printed, `last-error.txt` and the service's settings. A part it can't read is listed as a note instead of stopping it. The **Diagnostics file** button in the app's status bar makes the same zip and shows it in its folder. API keys, secrets, email addresses, remote addresses and your Windows user name are taken out, and app names and rules stay out unless you add `--include-apps`. The bug report form asks for it
- `onl stats hourly` and `onl stats daily` take `--csv`, and the API takes `?format=csv`, for usage history you can open in a spreadsheet
- `onl` works without an API key in a terminal run as administrator. When the API turns a change away for want of a key, it goes over the same local pipe the app uses
- Starting OpenNetLimit while it's already running brings the open window forward instead of starting a second copy. Starting it as administrator while a normal copy sits in the tray takes over from that copy, and a normal start while a copy runs as administrator brings that one forward, even when it runs under another administrator's account
- An error in the app is written to `crash.log` next to its settings and shown in a message, where before it closed the app with nothing to go on
- Right-click an app for a preset limit (128 KB/s, 512 KB/s, 1 MB/s or 5 MB/s) or Block, and select several apps to change them all at once
- The tray icon's tooltip says how many limits are active, or that the engine is paused or stopped, and the tray tells you when the engine stops or a data cap runs out
- An **Export** button on the History tab saves what the chart shows as a CSV file, with times in your time zone
- Screen readers can name every control in the setup wizard
- A rule can apply only on a metered connection, only on networks you name, or both. It switches on within a few seconds of joining that network and off within a few seconds of leaving it. Set it in the rule editor's Network section, where **Add current network** fills in the one you're on, or with `onl rules add --metered-only --network "Home WiFi"`. The Rules tab has a Network column, and `onl status` shows the network the PC is on and whether it's metered
- A data cap on a rule like that counts only what was used while the rule applied, so use at home can't spend a metered-only cap. Diagnostics files leave network names out, even with `--include-apps`

### Changed
- Windows title bars follow the app's dark or light theme, and so do tooltips, checkboxes, radio buttons, text boxes, right-click menus, expanders, dropdowns and column headers, with contrast that meets WCAG AA.
- Replaced the unmaintained `SharpDivert` NuGet wrapper with direct source-generated `[LibraryImport]` P/Invoke bindings to `WinDivert.dll` in `OpenNetLimit.Engine`, and added `ARM64` project configuration support alongside `x64` in projects, CI, and `scripts/build-release.ps1`.
- Upgraded `LiveChartsCore.SkiaSharpView.WPF` from `2.0.5` to `2.2.0` and `xunit.v3` to `4.0.4` (`xunit.v3.mtp-off` + `xunit.runner.visualstudio` `4.0.2` to preserve VSTest `--filter` and CI compatibility), and retargeted the UI probe harness to `net10.0-windows`.
- Driver errors 1275 and 577 now mention the driver-signing policy in Windows 11 build 26300 and later, beside HVCI and antivirus. `onl diagnose` records whether `WinDivert64.sys` is there, with its signer and the date its signature expires.
- The engine reads and sends up to 64 packets per driver call instead of one, which takes a lot of the overhead off fast transfers. A packet that has to wait for its limit goes out on a high-resolution timer at the time it's due. Windows' ordinary timers fire about every 15 ms, so delayed packets used to leave in bursts
- Rule lookups on the packet path no longer copy the rule list, so a long list costs less per packet
- The installer and `Install-Service.ps1` set the service to restart itself if it ever crashes
- The installer refuses Arm PCs with a message. WinDivert has no Arm driver, so the engine could never start there
- `Uninstall-Service.ps1` also stops the WinDivert driver and removes the service's event log registration
- The ZIP no longer carries the `assets` folder of logo and screenshot work, so the download is smaller
- The app list keeps one order, fastest download first, across refreshes. Clicking a column header picks another order, and that one stays

### Security
- Paths starting `\??\GLOBALROOT\` or `\??\Volume{GUID}\` could slip past the check that a file is on a local drive. All three places that read local files (VirusTotal lookups, the country database and signature checks) now share one check that closes that gap.
- Diagnostics bundles hide which program auto-paused the engine (`autoPausedByProcess` in `service-status.json`) unless you pass `--include-apps`.
- Updated the .NET 10 runtime and packages to 10.0.16 (SDK 10.0.405) and SQLite to 3.55.0, covering six .NET 10 runtime security fixes (including QUIC RCE) and two SQLite fixes
- The API key can be kept where only the service can read it. `onl api-key set` takes it piped in or at a prompt that doesn't show it (`--generate` makes one and prints it once), and `onl api-key clear` removes it. Both need an administrator, and the API uses the new key right away. The guide used to say to put the key in the service's registry environment, which any local user can read. A key still found there gets a warning in the service log and the Application event log at start, and a saved key wins over it
- Windows protection now also checks who a process runs as. Someone starting the real `svchost.exe` or `lsass.exe` from System32 under their own account no longer gets past every rule and Ask mode
- Webhook plugins check the address they actually connect to, never go through a proxy and don't follow redirects. Before, a proxy on the PC got checked instead of the webhook's own server. More reserved ranges are refused too, like IPv6 addresses that carry a private IPv4 one inside
- The local pipe limits how long a line can be and how many programs can be connected. A program that connects and says nothing is dropped after 10 seconds, and one past the limit is told the service is busy instead of waiting forever
- The REST API gives up on a request whose headers or body don't arrive within 30 seconds, keeps track of at most 4,096 callers, and treats a request it can't place as remote, not local
- VirusTotal lookups refuse files on network shares, device paths and links that lead to a share, as well as very large files, so the service never reaches out to another machine with its own account
- GeoIP lookups skip carrier-grade NAT addresses (100.64.0.0/10) and private addresses written in IPv6 form, so they never leave the PC
- CSV exports put a `'` in front of a name that starts like a spreadsheet formula, since a program's file name can start with `=`
- Connection names come only from DNS answers to a lookup this PC sent, so a forged reply can't put a name on an address and steer a rule on a site's name
- One caller of the REST API can have at most 16 requests going at once. More get a 429 answer
- The local pipe keeps a few places for programs run as administrator, so non-admin programs that connect and say nothing can't lock an administrator out
- The app and `onl` let the service check who they are and whether they're an administrator, and nothing more. A program posing as the service while it was stopped could otherwise act as them
- The service warns in its log and in the Windows Application event log when the API listens on plain http beyond this PC, where the key crosses the network unencrypted. The API guide shows how to use HTTPS or an SSH tunnel instead. `http://[::1]` now counts as this PC, like `127.0.0.1`

### Fixed
- Rules that name a publisher take effect as soon as the signature check in the background finishes, and a new data cap on such a rule starts counting from the right total.
- A country filter with an empty entry is refused when the rule is saved, and can't drop traffic if one gets through anyway.
- A data cap's percentage no longer goes negative when use runs far past a small cap, and `onl` refuses `--download` and `--upload` values too big to handle.
- Asking for stats while the service shuts down gets a clean answer instead of an error.
- An app that exits has its limit tracking cleared automatically. A flood of blocked UDP or QUIC packets no longer fills the Connection Log one row per packet, and the engine skips country lookups when no rule uses a country.
- Dark-mode tooltips are readable, and Light mode gives the chart and status dots enough contrast. Settings and the rule dialogs scroll on short screens. The Set limit window sets itself up in the right order, History's "ALL" label is translated, the Rules tab shows the right status for inactive profiles, Escape clears a search, Enter and Delete work on Rules and Alerts, and the power watch warns properly on exit.
- The setup wizard's sidebar and main buttons follow the Light theme with readable contrast. On Windows 10, the dropdown, expand and Ask prompt icons fall back to Segoe MDL2 Assets instead of showing empty boxes.
- Limit and Allow rules scoped to an IP, port, protocol, domain, or country now enforce their own speed cap (or exempt matching connections from a lower-priority process-wide limit) instead of being skipped during packet rate limiting.
- Set limit and Remove limit in the app list now tell you what happened. If the service turns the change down (a limit on a networking service, say, or the service isn't running), the Applications card shows why in red, where before it looked like the change went through. When it works, the card says what changed, like "Removed the limits on BITS (service), DoSvc (service)."
- The speed columns sort by speed. They used to sort by their text, so 9 KB/s came out above 10 MB/s.
- Packets no longer go out of order right after a limit changes. The new limit used to start with a full allowance, so the next packet left at once while earlier ones still waited behind the old one.
- A `rules.json` that an antivirus scan or backup had open when the service started used to load as no rules at all. The service now waits a few seconds for the file and tries again. The same goes for alerts, quotas, the whole-PC limit and Ask mode.
- `last-error.txt` keeps one line per problem. A second problem used to replace the first, and a pause and resume deleted problems that hadn't gone away.
- A stay-paused marker that couldn't be deleted at Resume is tried again every 30 seconds. Before, the next restart came up paused anyway.
- When Windows starts DNS, DHCP or another networking service inside a svchost that a limit already covers, the limit comes off within 2 seconds instead of up to 30.
- A rule on a service that Windows starts on demand, like BITS or Delivery Optimization, applies within 2 seconds of it starting inside a svchost that was already running. It used to wait up to 30. The same goes for a limit coming back once DNS or another networking service leaves that svchost.
- A svchost that exited right after a failed read of the service list went unnoticed, and the service held on to it.
- Scrollbars match the dark theme.
- The last few seconds of traffic before the service stops are kept in the history.
- A slow VirusTotal or GeoIP answer no longer leaves an API request hanging, or cuts off the app's connection to the service. It comes back as an error saying the lookup didn't answer in time.
- One webhook that times out no longer stops the plugins after it from getting the event.
- A rule on a site's name now also matches when the site is reached through an alias, like `www.youtube.com` served from Google's own host names.
- A rule's address filter with a space before or after it matches that address. It used to match nothing.
- On a small screen or at a high display scale, like 1920x1080 at 150%, the window opens inside the screen instead of past its top and bottom edges, so it can be moved and minimized. When the window is too short for the live chart and five apps, the chart steps aside and the app list gets its room. Where the screen has space, the window opens taller, so the list shows more apps below the chart (#8).
- The service no longer makes an empty `logs` folder in `%ProgramData%\OpenNetLimit`.
- The whole-PC limit now covers WSL, Hyper-V VMs and traffic the PC routes or shares. They used to slip past it.
- A VPN no longer counts twice against the whole-PC limit when Windows runs its VPN service beside BITS or another ordinary service, or when a WireGuard or OpenVPN tunnel is up next to an IPsec or GRE one. A VPN that only receives, or one that runs on port 53 or 123, keeps counting.
- Editing or turning off a rule that `onl` or the API had already deleted no longer brings it back. The Rules tab reloads and says the rule is gone, and `PUT /api/v1/rules/{id}` answers 404 for a rule that isn't there.
- A refused import names the rule that stopped it, by its place in the file, its name and what it's on.
- A connection opened again on the same ports no longer shows as closed and drops out of the list, and a closed connection keeps its byte totals instead of showing zero.
- A program the service couldn't open is tried again about once a minute, so it leaves the list once it exits.
- Traffic and connections no longer end up under the wrong app when Windows hands an exited app's process ID to a new program, or when the PC clock changes while apps run.
- After the PC clock is set back, a new svchost shows its services right away instead of up to 30 seconds later.
- Changing an app from its row after `onl` or the API deleted its rule now goes by the rules that are left, instead of failing.
- Resume stops naming a program that held the driver once that program has closed.
- The status bar's Active Rules counts only rules in effect right now, not ones turned off or outside their hours.
- Screen readers hear the main window's logo, speed cards and theme button in the app's language.
- Undo of a deleted rule works after the service restarts too. An older rule that new ones can't be (on svchost by its path, or on SharedAccess, icssvc or hns) used to be refused once the service had restarted.
- Teredo, IP-HTTPS and a third-party IPsec VPN no longer count twice against the whole-PC limit. Windows runs their helper in a shared svchost on PCs with less memory, and their traffic counted there and again on the tunnel.
- Teredo traffic that goes through a relay, or straight to another Teredo PC, no longer counts twice either. Only what went to the Teredo server was left out before.
- Rules for a named network work on Windows Server. Windows there has no connection cost to read, and that one failed read kept the service from ever learning which network the PC was on. It also missed Windows' notices when the network changed, so it fell back to checking every few seconds.
- The History tab's hourly labels show your local time. They were in UTC.
- The setup wizard highlights its first step when it opens, and its Next button keeps the right label after a language change.

## 1.1.0 (2026-11-15)

### Added
- Limits for Windows services. Windows Update, Delivery Optimization, BITS and the rest run inside svchost, which no rule could touch. Now the app list shows each svchost with the services in it, and Set limit on one puts the limit on a service, picked from a list when several share the process (the dialog names the ones the limit slows too). The rule follows the service when Windows restarts it in another svchost, including one that starts after the rule is added, and when the PC's clock is set back. When a svchost stops, its limit comes off before Windows can hand its process ID to another program, and what it downloaded still counts toward the service's data cap. The rule editor has a Service field, and the command line takes `onl rules add --service DoSvc`. A svchost running DNS, DHCP, RPC, the firewall, the connection sharing behind Mobile Hotspot and WSL, or another service Windows needs to stay online is never limited or blocked, and its row says "Windows (never limited)" with the reason in the menu. A rule on svchost, by name or by its path, or on one of those services is turned away with the reason, whether it's added, edited or imported. Older rules on svchost by name can still be edited and turned off
- `onl selftest` checks that limits work on your PC. It limits its own upload for a few seconds, measures loopback traffic against the limit, then removes the rule and checks the speed comes back
- A Windows installer. It sets up the service to start with Windows, adds OpenNetLimit to the Start menu and Apps & Features, and takes over a service you installed from the ZIP. Uninstalling removes the service and keeps your rules and history
- The app checks GitHub once a day for a newer release and shows it as a button in the status bar, which opens the release page. Nothing is downloaded or installed. Turn it off with the Updates button, or set `OPENNETLIMIT_NO_UPDATE_CHECK=1` to turn it off for everyone on a managed PC
- A loopback benchmark in `tools/OpenNetLimit.Bench` measures throughput, round trips and UDP loss. Run it with the service stopped and again with it running to see what the engine costs on your PC
- New issues on GitHub open a bug report form that asks for the version, how you installed it, `last-error.txt` and the self test output. Feature requests have their own form
- Pause for games. The tray menu, `onl pause` and `POST /api/v1/engine/pause` stop filtering and unload the WinDivert driver, for games like Valorant and Call of Duty whose anti-cheat won't run next to a packet driver. If another program still has the driver open, the tray and `onl pause` (exit code 2) name it, and the app tells you once the driver finally unloads. Resume brings everything back. If it can't start, for example because another program is still letting go of the driver, it stays paused, says why in the window (along with whatever still has the driver open) and tells you when you can try again. A failed resume unloads the driver again only if it loaded it itself, so it won't stop a driver that WireGuard or another program loaded meanwhile. The status also notices when another program loads the driver while you're paused. The app shows Paused instead of an engine error while it's off. An engine that stopped after errors keeps saying so while Resume tries to start it again, and shows as running as soon as it does
- Stay paused after restart, in the tray menu or as `onl pause --stay-paused`, keeps the engine off through reboots until you resume. Without it, a pause ends when the service restarts. If that choice can't be saved or cleared, the tray, `onl pause` and `onl resume` warn you
- A Rules tab in the app. It lists every rule with its limit, schedule, group and how much of its data cap is used, and you can add, edit, turn off or delete rules from it. Undo brings back a rule you deleted, in the same place in the list and with the data it had already used. One that comes back turned off starts its cap over once you turn it on, like any other rule turned off and on. One form covers hours and days, and a daily, weekly or monthly data cap that blocks or slows the app once it's used up. A rule can have just a cap with no speed limit. When something in the form is wrong, the box that needs fixing gets the focus. Speed alerts get their own list and form on the same tab. An error from the service that isn't plain text is shown as it came instead of closing the app
- Export and Import on the Rules tab save your rules to a file and load them back, on the same PC or another one. Import also reads the service's own `rules.json`, and a rule with the same ID replaces the one you have
- A whole-PC limit puts one cap on every app's traffic added together, and Windows Update and other Windows services count toward it too. Their DNS lookups don't, even when a big answer falls back to TCP, and a svchost that runs only Windows networking (DNS, DHCP and the like) doesn't count at all, so DNS over HTTPS stays out of it too. The Windows DNS Server role doesn't count either, answers it sends over TCP included. With a VPN like WireGuard, OpenVPN or Tailscale connected, what goes through it counts once, as the VPN's encrypted traffic, rather than a second time inside the tunnel. That covers VPNs whose encrypted side Windows itself sends, like WireGuard's and OpenVPN's kernel drivers. An IPsec or GRE VPN, whose encrypted side isn't something the limit can count, counts inside its tunnel instead, and so do Windows' own VPNs (SSTP, L2TP, PPTP and IKEv2). Inside Windows' own VPNs, and past a PPPoE or dial-up connection, traffic to a private address counts too, since that's a network at the other end of the link and not your own. Windows' own Teredo and IP-HTTPS adapters aren't taken for VPNs. Set it from the new card on the Real-time tab, with `onl pc-limit set --download 1024`, or with `PUT /api/v1/pc-limit`. It counts internet traffic only, so copies to a NAS or another PC on your network stay at full speed, unless you check **Count local network traffic too**. Traffic that never leaves the PC isn't counted either way, even when it's sent to the PC's own network address. A download cap leaves uploads at full speed and an upload cap leaves downloads alone. An app with its own limit stays under both, and the limit comes back after the service restarts. A limit with a misspelled field, a field given twice or no speed in it gets turned away with the reason, where it used to switch the limit off. In the card's dialog, OK only changes what you typed in or checked, so a limit changed from the command line while it was open isn't undone (even one the app hadn't shown yet), and a speed you didn't touch keeps its exact rate. Scripts get the same with `PATCH /api/v1/pc-limit`, which changes only the fields you send, and `DELETE` turns the limit off without touching the local network choice

### Fixed
- A program copied to a Windows name, like `lsass.exe` or `svchost.exe` in a downloads folder, no longer gets past every rule and the whole-PC limit. Only the real ones in System32 are left alone. The service also reads the path of protected Windows processes now, which it couldn't before. Set limit in the app list works on such a copy and puts the rule on its path, and a rule that names svchost along with the path of a copy is taken. When an app has more than one rule of its own, Set limit changes the one the service applies, skipping any that's turned off or outside its hours, so an older rule ahead of it can't hide the new limit. Set limit and Remove limit leave alone a rule that's on some other exact path, and on one of Windows' svchosts they leave a copy's rule alone too. Remove limit also takes off a rule with no app name that's on the app's exact path
- Apps that exit leave the app list and the API a few seconds later. Before, every program that ever ran stayed listed, and a new program that got an old one's process ID was shown under the old name with both traffic totals added together, so a service's data cap could fill up with another app's downloads. Now each one gets its own row, and a connection an exited app left open can't bring its name back onto the new one, even when Windows hands the ID on before the exit is noticed. An app that starts just as its connections are being looked up isn't mistaken for the one that had its ID before. What an exited app downloaded still counts toward its data cap
- Remove limit leaves an app's Allow rule alone. An Allow rule keeps a wider rule, like one on the app's folder, off that app, so deleting it could put a limit on the app you meant to free
- Rules and speed alerts are saved the moment they change. They used to be written only when the service stopped, so a crash or power cut lost every change since it started. A `rules.json` or `alerts.json` the service can't read is copied to `.unreadable` next to it (`.unreadable-2` and up if an older copy is there, which is never written over). Another file that only starts with the same name, like notes saved next to it or a copy renamed to `.unreadable-02`, isn't taken for one. The file itself stays as it is until you change a rule. If no copy can be made, the service turns rule, alert and whole-PC limit changes away until it's restarted, and the Rules tab says why. It says so even when the app isn't running as administrator, and edits stay off while the app reconnects to the service
- Rules with the same priority keep their order when you add, edit or remove another rule. With more than 16 rules, any change could shuffle them and switch which one applies to an app. A rule you delete and add back, by Undo or by importing it, goes back to its old place among them
- A rule list with an empty entry in it is refused with a reason instead of dropping the app's or CLI's connection, and a `rules.json` with one loads the rest of its rules
- A quota rule you delete and import again in the same period carries on with what it had used. It started over from zero, so a used-up app got its whole allowance back. Turning the rule or its cap off and on again starts the cap over, so that's how to reset a used-up cap by hand. That works even when two windows or scripts turn it off and on at nearly the same moment, which could leave the app blocked before
- A quota that blocks or slows an app now kicks in within about a second of running out. Usage was only checked every 30 seconds, so a fast download could run well past its cap (a 1.5 MB quota let 7.7 MB through on a 300 KB/s download). Quotas that only warn are still checked every 30 seconds
- A quota that runs out between two checks, like during a fast download, no longer sends a "nearly used up" warning after its "used up" alert
- Quotas keep what they've used when the service restarts, so a reboot or an update no longer hands a used-up app its whole allowance back. The service saves quota use to `quotas.json` next to the rules. A quota whose day, week or month ended while the service was off starts over, and so does one whose rule now points at another app or another period. When the rules file won't load, the saved use waits for it to be fixed instead of being thrown away
- Weekly and monthly quotas now start over when the PC was asleep or off through Monday or the 1st. They used to reset only when the service happened to be running on that exact day, so a laptop shut on Sunday night kept last week's use until the next Monday
- Scripts can add rules one by one through the API without running into `429`. The old limit of 10 requests in 10 seconds stopped a script that adds rules one at a time after about 10 changes. Each caller now gets a burst of 100 and then 50 a second, and a request past that waits its turn instead of failing. Wrong API keys get a separate budget of 10 tries that comes back one every 6 seconds, and a try is used the moment a wrong key arrives, so sending guesses all at once doesn't get more of them in. Every program on the PC counts as one caller, and every `429` says how long to wait in `Retry-After`
- A service that isn't running as administrator refuses rule and alert changes and says why. It used to take them and lose them, since it never loaded the saved rules and doesn't save over them. While it refuses, the app greys out every button that makes a change, and its tooltip and the empty Rules tab give the reason
- When the app can't read the rules from the service, the Rules tab no longer says you have no rules or no alerts
- Long tray balloons, like a bandwidth alert for a program with a long name, end in "…" after the last whole word instead of Windows cutting them off mid-word at 255 characters. When a warning adds a sentence of its own, that sentence stays whole and the rest gets shortened. The "…" never joins onto a sign left before a line break
- Rules and alerts typed with `.exe` (like `steam.exe`, the README's own example) match the app. Windows names processes without the extension, so those rules never applied. History lookups by name accept `.exe` too
- The packet engine starts again. The WinDivert flow layer was opened with the wrong flags and Windows refused it with error 87, so the service ran but never filtered anything (#3)
- Apps show up in the list again. Flow addresses were read in the wrong byte order, so no packet was ever matched to the app that sent it (#4)
- Downloads and connections that were already open when the engine started are now credited to their app, and so are the many new flows Windows reports as belonging to System (#4)
- A limit now holds an app to the rate you set. Packets that had to wait were never charged against the limit, so a 256 KB/s rule let curl run at almost 5 MB/s
- Limits reach apps that start or reconnect after the rule was added
- Removing or changing a rule also reaches apps that are idle or have exited, and a new app that gets an old app's process ID no longer inherits its limit
- The Limit column shows the rate each app is held to
- Speeds no longer drop to 0 B/s when the app, the CLI and the history writer read the engine at the same time, and usage history counts every byte once
- Finishing or skipping the first run wizard no longer closes the whole app (#1)
- When the engine can't start, the app says why and stays on that message instead of flipping between Connecting and Service not running (#1, #3)
- Right-clicking an app selects it, so Set bandwidth limit works from the menu. When the menu is disabled it tells you why (#1)
- Changes made from the app were always rejected as unauthorized, even when it ran as administrator. The service checked who was connected before the client had sent anything, which Windows doesn't allow (#1)
- `onl rules add` works. The service only took rule actions as numbers while the CLI sends names (#1)
- The control pipe stays up when the service isn't elevated or the engine fails to start, so the app and CLI can still report the problem
- DNS answers are cached from responses again, which gives domain rules something to match
- Fast downloads no longer stall, and short bursts of traffic no longer lose packets while the engine catches up. The driver's packet queue was left at its small default, and the driver dropped whatever didn't fit without reporting it
- Packet engine errors show up in the service log and the Windows event log. They used to go where only a debugger could see them
- Stopping the service takes a fraction of a second instead of up to 10 seconds, so uninstalling, updating and shutting down Windows don't wait on it
- When the service isn't installed, the app points you to the setup first and to `Install-Service.ps1` only for the ZIP
- A quota set to block now blocks. It used to set a limit of zero, which the engine reads as no limit at all, so the app kept going at full speed. The block covers every app the rule matches, rules by path included, and lifts when the quota period resets
- Saving a rule no longer lifts a quota's throttle. It used to put the throttled app back on its normal limit. The throttle still ends when the quota period resets, or when you raise the quota's limit far enough, remove the rule or point it at another app
- Scheduled rules switch on and off within a minute of their start and end times. Before, a rule only followed its schedule after some rule was edited
- Raising a used-up quota's limit above the one it ran out at, and above what the app has used, gives the app its traffic back right away. Lowering the limit keeps the quota used up, and so does raising it again to anything up to the old limit. For a quota that isn't used up, a new limit or warning level that leaves the app under the warning level means it's warned again once it gets there
- Pointing a quota rule at a different app starts that app's quota from zero. It used to inherit the old app's usage, so the new app could be blocked at once
- A quota you add while the service is running counts from the moment you save it. An app that had already downloaded a lot was blocked as soon as the rule went in
- Two quota rules on the same app name (say, Chrome in two folders) each keep their own limit. Quotas on rules that only name a folder are counted too
- Traffic that a Block rule or a used-up quota drops no longer counts as the app's usage, so a blocked app shows 0 B/s and its quota stops filling
- Importing an exported rules file a second time updates its rules instead of adding a second copy of each. Rules that share an id each get their own, so each one can be edited or deleted separately
- Quota alerts sent to plugins report the usage they fired at. A quota period reset right after could make a plugin see 0 bytes used
- The engine starts when another WinDivert program has left its driver registered to a folder it since deleted. OpenNetLimit removes that leftover registration and loads its own driver. Before, it refused to start with an error that didn't name the cause
- When antivirus quarantines `WinDivert64.sys`, the startup error says so and names the folder the file belongs in
- If another program is still loading the WinDivert driver when the service starts, the service waits for it to finish (up to 10 seconds) before opening the driver. Opening it partway through its load can crash Windows
- Adding, changing or importing a rule with no program name or path closed the client's pipe connection, and the REST API answered 500. Both now answer with the reason, and REST returns 400
- Imported rules can spell out their action and direction as names (`"action": "Block"`). Import used to accept only numbers
- The control pipe's `EXPORT_RULES` answers on one line like every other command. It sent indented JSON, so a client reading line by line got only `[`
- Table cells in the app have padding and sit centered in their rows. The text used to hug the top left corner
- A speed alert set on a program's full path no longer goes off for apps whose path Windows won't share, like protected system processes. It used to fire for every one of them. An alert sent through the API or a file with a blank path goes by its name alone, where it used to never fire for apps with a known path
- Usage history finds an app however its name is typed. `onl stats hourly --process Steam` used to come back empty for `steam`, and a name with a space or `&` in it got cut short. Days where Windows reported the same app under two spellings now add up into one row

### Changed
- OpenNetLimit runs on .NET 10, the current long-term support release. Microsoft stopped patching .NET 8 on November 10, 2026. The release builds bundle the runtime, so there's still nothing extra to install. Building from source needs the .NET 10 SDK
- The service loads your saved rules before the REST API starts, so a script that calls the API right after a restart never sees an empty rule list

## 1.0.2 (2026-09-12)

### Changed
- Added a version-free README hero built from the approved crossing-lanes mark and a current product capture
- Put the hero at the top of the README and removed the repeated live-dashboard view from the body
- Replaced the versioned social artwork with the same evergreen composition
- Archived the earlier card, both reviewed layouts, reduced-width proofs, and current private-desktop captures
- Added a repeatable hero renderer and regression checks for placement, duplication, dimensions, copy, and selected-art parity

## 1.0.1 (2026-09-07)

### Changed
- Archived the original crossing-lanes logo directions and prior social artwork with machine-readable selection records
- Preserved the approved app-icon concept as an untouched brand master
- Refreshed all five product screenshots from the versioned desktop build
- Updated the GitHub social preview footer for v1.0.1 without changing its approved composition
- Rebuilt the self-contained Windows x64 release package and checksum

## 1.0.0 (2026-09-06)

### Added
- New OpenNetLimit logo, Windows icon family, product screenshots, and social preview artwork
- Redesigned WPF dashboard with clearer status, traffic summaries, history charts, and limit editing
- Cohesive dark and light themes with accessible chart labels and higher-contrast controls
- Isolated marketing capture tool with realistic fixture data and blank-render detection
- Reproducible Windows x64 release packaging with service install and removal scripts
- First-run setup wizard: 3-page guided walkthrough for new users (requirements, tips, finish)
- Wizard shows on first launch, stores completion marker in %LocalAppData%\OpenNetLimit
- Skip button available on all wizard pages
- Comprehensive README with feature list, setup guide, IPC protocol reference, troubleshooting
- Accessibility: AutomationProperties on limit dialog text boxes
- Quota management: daily/weekly/monthly data caps per app with QuotaConfig on rules
- QuotaTracker monitors usage vs limits, fires warning and exceeded events
- Auto-throttle or auto-block when quota exceeded (configurable per rule)
- Warning threshold (default 80%) triggers notification event before quota hit
- Bandwidth priority system: High/Normal/Low priority on rules
- Profile system: ProfileName field on BandwidthRule for grouping rules into profiles
- QUOTAS IPC command returns all quota states with usage percentages
- Windows service detection: identifies svchost service names via SCM API
- UWP/Store app detection: identifies AppX package names via GetPackageFullName
- ServiceName and AppxPackage fields on ProcessTrafficInfo for display
- SQLite-backed traffic statistics: per-process hourly and daily byte counters
- TrafficStatsDb with upsert-on-conflict aggregation, WAL mode, 90-day auto-purge
- STATS_HOURLY, STATS_DAILY, STATS_TOP IPC commands for querying historical data
- Real-time traffic chart (LiveCharts2): 60-second scrolling download/upload graph
- Chart shows download (blue) and upload (green) with smooth line rendering
- Historical data query: top processes by total bandwidth, per-process time series
- Bounded packet scheduler: rate-limited packets enter per-process queues instead of blocking the capture thread
- PacketScheduler with 512-packet per-process queue limit, 2-second max delay, and automatic drop policy
- Delay/drop/sent counters on PacketScheduler for observability
- Graceful queue flush on shutdown (all queued packets reinjected)
- WPF UI connects to service via named pipe with auto-reconnect
- Live process list with per-second bandwidth and total byte display
- Honest connection states: Disconnected (gray), Connecting (orange), Connected (green), Error (red)
- Auto-reconnect every 3 seconds when service is not running
- 1-second polling for traffic snapshots and rule counts
- Proper ViewModel disposal on window close
- Rule scheduling: time-of-day and day-of-week recurring schedules on BandwidthRule
- Import/export rule sets via IPC (EXPORT_RULES / IMPORT_RULES commands)
- Import supports merge (append) and replace modes
- DNS resolver with 10-minute cache for reverse-resolving IP addresses to hostnames
- Connection logger: rolling log of established, deleted, and blocked connections (max 10K entries)
- CONNECTION_LOG IPC command returns last 100 log entries
- Blocked events include matching rule name for debugging
- Connection blocking: rules with Action=Block drop matching packets silently
- TotalBlocked counter on interceptor for blocked packet tracking
- PacketsBlocked exposed via STATUS diagnostic command
- System tray icon with Show/Exit context menu
- Minimize-to-tray: window hides when minimized, double-click tray icon to restore
- Right-click context menu on process list: Set Bandwidth Limit / Remove Limit
- SetLimitDialog for entering download/upload limits in KB/s
- Wildcard pattern matching for rule paths (`*\chrome.exe`, `C:\app?.exe`)
- Accessibility: AutomationProperties on all key UI elements (status, summary, process list, status bar)
- LiveSetting=Polite on connection status for screen reader announcements
- Keyboard tab navigation cycle on main window
- Directory.Build.props with NuGet audit (moderate level, all mode)
- UI displays permission mode (Administrator / Read-only) in status bar
- Admin detection on UI startup determines available actions
- Per-connection byte tracking with thread-safe AddBytesSent/AddBytesReceived on ConnectionInfo
- IPv4/IPv6 detection on connections (IsIPv6 property)
- Network loop records per-connection bytes alongside per-process totals
- Diagnostic STATUS command returns service uptime, active flows/rules, packet delay/drop/sent counters
- DiagnosticInfo model in Core for structured status reporting
- Structured console logging with timestamps in service
- Log directory created at %ProgramData%\OpenNetLimit\logs
- RuleReconciler: rule changes atomically update live rate limiter state via OnRulesChanged event
- Rule file versioning: schema envelope with version field, backward-compatible with legacy array format
- Atomic rule file save (write to temp, rename) prevents corruption on crash
- WinDivert native binaries (WinDivert.dll, WinDivert64.sys) automatically included via Native.WinDivert NuGet package
- Third-party license notices (THIRD-PARTY-NOTICES.txt) documenting WinDivert LGPL/GPL and SharpDivert MIT
- README updated with current project status, WinDivert trust/HVCI/EDR guidance, and troubleshooting
- Fail-safe service lifecycle: validates admin privileges before starting interceptor
- Graceful shutdown: interceptor stop and rule save wrapped in try/catch to prevent data loss
- Last-error recording: writes startup/crash errors to %ProgramData%\OpenNetLimit\last-error.txt
- Rule load failure recovery: starts with empty rule set instead of crashing
- Pipe server crash isolation: logged and recorded without taking down the engine
- Data directory auto-creation on startup
- REST API for local automation and third-party integration (`/api/v1/status`, snapshots, processes, rules, stats, quotas, connection log)
- Optional remote administration via explicit non-loopback REST bind and API key
- Keyed REST rule mutation endpoints for add/update/delete/import
- Optional VirusTotal process verification using local SHA-256 hashes and cached file reports
- `VERIFY_PROCESS` IPC command and REST verification endpoints for executable reputation checks
- Optional cached GeoIP lookup for public remote IP country/city display
- `GEOIP` IPC command and REST GeoIP endpoints with private-address suppression
- Bandwidth alert rules with per-process/path thresholds, cooldowns, persistence, and recent event history
- Tray balloon notifications for newly triggered bandwidth alerts in the WPF UI
- Alert rule/event IPC commands and REST endpoints
- Manifest-based webhook plugin system for alert and quota events
- Plugin list/reload IPC commands and REST endpoints
- Persisted dark/light WPF theme support with a status-bar toggle
- English/Spanish WPF localization with a persisted status-bar language toggle

### Security
- Updated Microsoft.Data.Sqlite to 8.0.30 and SourceGear.sqlite3 to 3.53.4, removing the vulnerable SQLitePCLRaw 2.1.6 dependency
- Secured named-pipe IPC with explicit ACL (Administrators: FullControl, Users: ReadWrite)
- Added client identity checking via impersonation for mutation commands
- Mutation commands (ADD_RULE, REMOVE_RULE, UPDATE_RULE) require administrator privileges
- Read-only commands (SNAPSHOT, RULES, PROCESSES, STATUS) available to all authenticated local users
- Added IPC protocol definitions with versioning and command validation
- Input length limits prevent oversized command injection
- Fixed REMOVE_RULE bug that was calling RemoveAll() instead of removing only the specified rule
- REST API is loopback-only by default; non-loopback listener prefixes require `OPENNETLIMIT_ENABLE_REMOTE_API=1` and `OPENNETLIMIT_API_KEY`
- REST mutations require `X-OpenNetLimit-Key` or bearer token authentication
- VirusTotal verification is opt-in via `OPENNETLIMIT_VIRUSTOTAL_API_KEY`, sends hashes only, and requires admin/keyed access
- GeoIP lookups are opt-in via `OPENNETLIMIT_GEOIP_ENABLED=1`, require admin/keyed access, and never query private, loopback, link-local, or multicast addresses
- Alert rule mutations require existing admin/keyed control-plane access
- Plugins are opt-in via `OPENNETLIMIT_PLUGINS_ENABLED=1` and dispatch webhook events only; no in-process plugin DLL/script loading

### Fixed
- Fixed QuotaTracker period reset: quotas now track a baseline so `ResetPeriod()` correctly counts only bytes since the reset, not cumulative totals
- Fixed PipeServer admin impersonation: `IsClientAdmin` now captures client identity inside the `RunAsClient` callback instead of reading the service's own token afterward
- Fixed TrafficStatsDb thread safety: all SQLite operations now serialized via lock to prevent corruption from concurrent stats/purge timer threads
- Fixed payloadLength calculation: uses WinDivert `Data.Length` (actual payload) instead of `packet.Length` (full packet including IP/TCP/UDP headers)
- Fixed SetLimitAsync: updates existing rule for a process instead of creating duplicates on repeated limit changes
- Fixed PipeClient thread safety: SemaphoreSlim serializes concurrent send/receive pairs to prevent interleaved pipe I/O
- Fixed DnsResolver TOCTOU: merged separate cache and expiry dictionaries into a single ConcurrentDictionary with a record struct entry
- Bounded MainViewModel._seenAlertIds to prevent unbounded memory growth in long-running UI sessions
- Extracted shared WildcardMatcher utility in Core, replacing three duplicate implementations in BandwidthRule, BandwidthAlertRule, and BandwidthAlertTracker
- Cached ProcessIdentifier service name lookups with 60-second TTL to avoid enumerating all Windows services on every svchost flow
- Upgraded LiveCharts2 from pre-release 2.0.0-rc4.5 to stable 2.0.5
- Protected system processes (svchost, lsass, csrss, dns, etc.) are now exempt from rate limiting and blocking to prevent network starvation from overly broad wildcard rules
- Added WDAC/EDR enterprise deployment documentation to README with WinDivert SHA-256 hashes, WDAC allowlist XML, and EDR allowlist steps for common products
- Rule conditions: rules can now filter by remote IP address (exact or CIDR subnet), remote port, and protocol (TCP/UDP). Interceptor evaluates connection-level conditions per packet via `FindMatchingRule` overload
- Added `ProtocolFilter`, `MatchesConnection`, and `HasConnectionFilters` to `BandwidthRule` model; existing `RemoteAddressFilter`/`RemotePortFilter` fields now active in rule evaluation
- App groups: rules can be assigned to named groups via `GroupName` field. `GROUPS` and `GROUP_RULES` IPC commands, `GET /api/v1/groups` and `GET /api/v1/groups/{name}` REST endpoints for querying groups and their rules
- CLI tool (`onl`): scriptable rule management, status queries, stats, group queries, and import/export via the REST API. Supports `OPENNETLIMIT_API_URL` and `OPENNETLIMIT_API_KEY` environment variables

### Security
- Added SourceGear.sqlite3 as the native SQLite provider and updated it to 3.53.4
- Added PluginManager SSRF protection: webhook URLs targeting loopback, private RFC1918, or link-local addresses are rejected at manifest validation
- Added 10-second HTTP timeout on plugin webhook dispatch to prevent indefinite hangs
- DPAPI-protected API key storage: service checks `%ProgramData%\OpenNetLimit\apikey.protected` (encrypted with LocalMachine scope) when `OPENNETLIMIT_API_KEY` env var is not set
- Rules support `CountryFilter` array for country-code-based connection filtering using the existing GeoIP infrastructure
- RESX-based localization: replaced hardcoded string dictionaries with `Strings.resx` (English) and `Strings.es.resx` (Spanish) resource files via `ResourceManager`. New languages can be added by dropping satellite assemblies without code changes
- RTL language support: main window applies `FlowDirection.RightToLeft` when the current UI culture uses a right-to-left script

- DNS-based rule matching: rules can specify `DnsDomainFilter` to match traffic by resolved domain name. Supports exact domains (`cdn.example.com`) and wildcard subdomains (`*.example.com`). DNS responses (UDP port 53) are parsed in real-time to build an IP→domain correlation cache used during rule evaluation. DnsDomainCache holds up to 50K entries with TTL-based expiry.
- Historical bandwidth timeline: new History tab with scrollable column chart showing per-process hourly/daily bandwidth from SQLite stats database; process filter dropdown and hourly/daily granularity toggle; localized in English and Spanish
- Fixed History tab Daily radio button: clicking "Daily" now correctly switches chart to daily granularity (was unbound, chart always showed hourly data regardless of selection)
- Quota enforcement: quotas with OnExceeded=Throttle now reduce process rate to ThrottleBytesPerSecond; OnExceeded=Block drops traffic to zero. Limits revert on quota period reset via rule reconciliation.
- Fixed FlowTracker data race: RegisterFlow creates new ConnectionInfo instead of mutating shared object; UnregisterFlow replaces entry to avoid torn DateTime? reads by PurgeStale
- Fixed DnsResponseParser out-of-bounds: compressed DNS pointer targets are now bounds-checked
- Fixed WinDivertInterceptor StartAsync race: `_isRunning` set before task launch to prevent concurrent StopAsync from missing running tasks
- Fixed WinDivertInterceptor Dispose deadlock: uses ConfigureAwait(false) to avoid synchronization context deadlock
- Fixed PipeClient Disconnect/SendCommandAsync race: stream references captured under lock before I/O; Disconnect acquires same lock
- Fixed ConnectionLogger/BandwidthAlertTracker trim TOCTOU: Count check moved inside lock to prevent over-trimming under contention
- Fixed BandwidthAlertTracker stale-entry prune: uses maximum rule CooldownSeconds instead of hardcoded 300s, so long-cooldown alerts are not re-fired early
- Fixed RestApiServer body-read DoS: reads with hard byte cap on the stream instead of reading entire body before checking size, preventing chunked-encoding OOM attacks
- Fixed DnsResolver cache eviction: when all entries are fresh and cache exceeds capacity, evicts oldest entries instead of silently growing past limit
- Fixed HistoryViewModel CancellationTokenSource leak: old CTS disposed before replacement
- Fixed RuleEngine.ImportRules: imported rules now validated (must have ProcessName or ProcessPath), matching AddRule/UpdateRule behavior
- Fixed QuotaTracker.Update: uses QuotaState.PercentUsed property instead of duplicating the percentage formula
- Removed dead pass-through properties from PipeServer (DiagnosticProvider, ConnectionLogProvider, StatsProvider, QuotaTracker). EngineWorker sets these on ControlPlaneState directly
- Fixed CLI import stdin DoS: reads with 1MB hard cap matching REST API body limit
- Extracted shared EnvHelper.IsEnabled utility, removing four copy-pasted implementations across RestApiOptions, GeoIpOptions, PluginOptions, VirusTotalOptions
- Fixed TrafficMonitor first-packet race: replaced AddOrUpdate with GetOrAdd + atomic AddBytes, preventing silent byte loss when two threads race on a new process
- Removed unused BandwidthPriority enum and field from BandwidthRule (dead data never read by any runtime code)
- Download/upload speed colors now use theme-aware DynamicResource brushes (DownloadBrush/UploadBrush) that adapt to light/dark themes
- SetLimitDialog: inline validation with red border and error text replaces blocking MessageBox; screen-reader-friendly with LiveSetting=Assertive
- Disabled context menu items now show tooltip explaining "Administrator privileges required"
- DataGrid columns use star-sizing instead of hardcoded pixel widths for DPI/font-size resilience
- Fixed time-dependent RuleSchedule tests: use fixed local-time DateTime values instead of DateTime.Today to avoid midnight/timezone fragility
- DnsResolverTests: failure test is now resilient to captive-portal DNS that resolves all addresses
- Added PacketScheduler tests: MaxDelay drop, queue capacity enforcement, multi-process isolation, RemoveProcess behavior (5 new tests)
- Fixed BandwidthAlertTracker event trimming race: uses lock-based approach matching ConnectionLogger
- Fixed BandwidthAlertTracker.GetRecentEvents: array snapshot + slice from end instead of O(n) Reverse()
- Fixed PluginManager SSRF: webhook URLs with hostnames (non-IP) are now rejected at manifest validation
- Fixed QuotaTracker mutable state leak: GetAllQuotaStates/GetQuotaState return defensive copies
- Fixed EngineWorker quota reset timer race: _lastQuotaResetCheck uses Interlocked long ticks
- Fixed ParseIPv6Addr hot-path allocation: constructs IPAddress from 16-byte stackalloc span
- Fixed TrafficMonitor snapshot TOCTOU: exchanged values captured in locals, totals computed from locals
- Fixed TrafficMonitor TakeSnapshot returning live mutable references: creates shallow copy per ProcessTrafficInfo
- Fixed PacketScheduler stale queue accumulation: empty queues idle >5 minutes pruned in DrainReady
- Fixed WinDivert handle leak: StartAsync disposes partially-opened handles on failure
- Fixed HistoryViewModel concurrent LoadDataAsync: cancels previous load on new request
- Prune BandwidthAlertTracker _lastTriggered: entries older than 300s removed at start of each Update sweep
- Added RuleSchedule tests: daytime/overnight wrapping, day-of-week, boundary conditions
- Added DnsResponseParser tests: AAAA records, truncated payloads, invalid pointers, oversized responses
- Added IPv6 CIDR matching tests: /64 and /128 prefixes

### Fixed
- Enabled TreatWarningsAsErrors in Directory.Build.props. Nullable analysis and CS-series warnings now break the build
- Added WinDivert driver signature validation at startup: logs warning if binary certificate is expired, with link to WinDivert#397 and cross-signing policy context
- Fixed ConnectionLogger counter drift: replaced Interlocked.Increment/_count with lock-based trim using ConcurrentQueue.Count directly
- Eliminated ParsePacket IPAddress string roundtrip. IP addresses now construct from bytes through stackalloc spans with zero string allocation in the packet-processing loop
- Added TrafficStatsDb purge transaction: hourly and daily DELETEs now wrapped in a transaction for atomicity
- Validated BandwidthRule requires ProcessName or ProcessPath: AddRule/UpdateRule throw ArgumentException for rules that cannot match any process
- Added quota period auto-reset: daily quotas reset at midnight, weekly on Monday midnight, monthly on 1st midnight via timer in EngineWorker
- Added DnsResolver cache eviction: max 10,000 entries with periodic pruning of expired entries
- Added DnsResolver and ConnectionLogger unit tests covering cache behavior, entry trimming, and recent retrieval
- Fixed RuleSchedule UTC time comparison: schedule start/end times now evaluated against local time instead of UTC
- Fixed REST API rate-limiter dictionary leak: idle rate limiters (>10 minutes) are now pruned and disposed
- Fixed PluginManager IPv4-mapped IPv6 SSRF bypass: `::ffff:192.168.x.x` addresses now correctly detected as private via MapToIPv4
- Fixed silent crash in WinDivert capture loops: non-cancellation exceptions (driver faults, I/O errors) are now caught, logged, and retried with backoff; persistent failures (10 consecutive) set `_isRunning = false`
- Fixed TrafficMonitor snapshot race: `CurrentDownloadBytesPerSecond`/`CurrentUploadBytesPerSecond` now use volatile-backed fields to prevent torn reads by concurrent pipe/REST/UI callers
- Fixed PacketScheduler dispose race: `_sendLock` serializes DrainReady timer callback and Dispose flush loop to prevent concurrent WinDivert handle access
- Fixed FlowTracker memory leak: closed flows are now purged every 5 minutes (PurgeStale was dead code)
- Fixed named pipe squatting vulnerability: first pipe instance uses FirstPipeInstance flag to prevent attackers from pre-creating the pipe name
- Fixed DnsResolver swallowing OperationCanceledException: shutdown cancellation is now properly propagated instead of being caught and cached as null
- Fixed QuotaTracker unsynchronized state mutation: per-state lock prevents torn reads and double-fire of warning/exceeded events under concurrent timer ticks
- Fixed CLI crash on invalid numeric input: --download, --upload, and --port now validate with TryParse and show user-friendly error messages
- Pinned floating NuGet versions (Microsoft.Data.Sqlite 8.0.11, ProtectedData 8.0.0) for reproducible builds
- Added pipe server auto-restart with exponential backoff (1s to 30s) on crash. IPC recovers without a service restart
- Fixed PluginManager SSRF gap for IPv6 ULA (`fc00::/7`) and link-local (`fe80::/10`) addresses
- Fixed ConnectionLogger.GetRecent O(n) performance by replacing Reverse().Take() with an array slice from the end
- Made WinDivertInterceptor.IsRunning thread-safe via volatile backing field
- Enhanced driver load failure diagnostics: last-error.txt now includes HVCI, EDR, and driver signing troubleshooting steps
- Added Windows Event Log integration: service events written to Application log under "OpenNetLimit" source
- RuleEngine now returns defensive copies from GetRule, GetAllRules, FindMatchingRule, and GetRulesByGroup. Callers can no longer mutate internal state
- Added REST API rate limiting: 10 requests per 10-second window per caller IP; returns 429 when exceeded
- Exposed IPacketInterceptor diagnostics (TotalBlocked, TotalDelayed, TotalDropped, TotalSent, GetRecentConnectionLog) through the interface. EngineWorker no longer downcasts to WinDivertInterceptor
- Replaced DPAPI LocalMachine API key storage with Windows Credential Manager (CredWrite/CredRead) scoped to the service account; legacy DPAPI keys auto-migrated on first load
- Restored solution build: all 5 projects (Core, Engine, Service, UI, Tests) compile successfully
- Fixed WinDivertInterceptor to use correct SharpDivert 1.1.0 API (enums, RecvEx tuple return, address access, packet parsing)
- Fixed TrafficMonitor thread-safe byte counters (Interlocked.Add on ProcessTrafficInfo backing fields)
- Fixed test project TFM mismatch (net8.0 → net8.0-windows to match Engine dependency)
- Fixed PipeServer using-statement nesting syntax error
- Added missing `using Xunit;` directives in all test files
- Pinned .NET SDK to 8.0.x via global.json to avoid broken .NET 9 SDK test runner
- Traffic snapshots now preserve executable paths when available, enabling process verification and path-aware integrations

## Roadmap archive, 2026-08-10: ROADMAP.md

<details>
<summary>Original roadmap snapshot</summary>

````markdown
# OpenNetLimit development roadmap

## Vision

An open-source, per-application bandwidth limiter and network monitor for Windows. It is a free alternative to NetLimiter built on WinDivert.

---

## Future (Post-1.0)


---

## Technical Decisions

| Decision | Choice | Rationale |
|---|---|---|
| Packet interception | WinDivert (user-mode) | Signed driver included, no kernel dev needed, MIT-compatible |
| .NET wrapper | SharpDivert NuGet | Thin, maintained C# bindings for WinDivert 2.x |
| Runtime | .NET 8 (LTS) | Long-term support, good performance, modern C# features |
| GUI framework | WPF | Native Windows, rich data binding, mature ecosystem |
| Service hosting | .NET Worker Service | Built-in Windows service support via `Microsoft.Extensions.Hosting.WindowsServices` |
| IPC | Named Pipes | Simple, fast, built into .NET, no external dependencies |
| Statistics DB | SQLite (via Microsoft.Data.Sqlite) | Embedded, zero-config, good for time-series aggregation |
| Charts | LiveCharts2 | Open-source, WPF-native, good real-time performance |
| Rate limiting | Token bucket | Smooth bandwidth enforcement, industry standard algorithm |
| License | MIT | Maximum adoption, compatible with WinDivert's LGPL |

---

## Architecture Overview

```
┌─────────────────────────────────────────────────────┐
│                   WPF GUI (UI)                       │
│  Process list │ Traffic charts │ Rule editor          │
└───────────────────────┬─────────────────────────────┘
                        │ Named Pipes (IPC)
┌───────────────────────▼─────────────────────────────┐
│              Background Service                      │
│  Rule Engine │ Traffic Monitor │ Stats (SQLite)       │
└───────────────────────┬─────────────────────────────┘
                        │ In-process
┌───────────────────────▼─────────────────────────────┐
│                    Engine                            │
│                                                      │
│  ┌─────────────┐    ┌──────────────────────────┐     │
│  │ Flow Tracker │    │ Process Rate Limiter     │     │
│  │ (FLOW layer) │    │ (token bucket per proc)  │     │
│  │             │    │                          │     │
│  │ Maps 5-tuple│───▶│ Queues packets when      │     │
│  │ → processId │    │ over budget, releases    │     │
│  └─────────────┘    │ on token refill          │     │
│                     └──────────────────────────┘     │
│  ┌──────────────────────────────────────────────┐    │
│  │ WinDivert Interceptor (NETWORK layer)        │    │
│  │ Captures all packets, parses headers,         │    │
│  │ looks up process via FlowTracker,             │    │
│  │ applies rate limiting, reinjects              │    │
│  └──────────────────────────────────────────────┘    │
└──────────────────────────────────────────────────────┘
                        │
              WinDivert Driver (kernel)
                        │
                 Windows Network Stack
```
````

</details>
