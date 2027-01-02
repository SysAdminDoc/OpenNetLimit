![OpenNetLimit's main window, with live download and upload rates above the per-app table and its limits](assets/screenshots/02-live-traffic.png)

<h1 align="center">OpenNetLimit</h1>

<p align="center"><strong>See which apps use your connection. Set the limits that matter.</strong></p>

<p align="center">
  <a href="https://github.com/SysAdminDoc/OpenNetLimit/releases/latest"><img alt="Version 1.4.0" src="https://img.shields.io/badge/version-1.4.0-27C7F3?style=flat-square"></a>
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-4BE5A2?style=flat-square"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0A84FF?style=flat-square">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-6D4AFF?style=flat-square">
</p>

<p align="center">
  <a href="https://ko-fi.com/X8K126YVER">
    <img height="42" src="https://storage.ko-fi.com/cdn/kofi2.png?v=3" alt="Buy me a coffee on Ko-fi" />
  </a>
</p>

<p align="center">
  <sub><em>If this project helps you, a coffee helps me keep working on it.</em></sub>
</p>

<p align="center">
  <a href="https://github.com/SysAdminDoc/OpenNetLimit/releases/latest"><strong>Download for Windows</strong></a>
  ·
  <a href="#quick-start">Quick start</a>
  ·
  <a href="docs/automation-api.md">Automation guide</a>
</p>

OpenNetLimit shows how much bandwidth each Windows app is using and lets you cap or block any of them. It runs locally, keeps traffic history in SQLite and enforces limits through WinDivert.

Use it when a download is wrecking a call or when a background app is chewing through a hotspot allowance. OpenNetLimit shows the culprit and lets you act without replacing your firewall.

## What it does

| Capability | What you get |
|---|---|
| Live traffic | Current download and upload rates for each active process, the connections each one has open, and a rolling connection chart |
| Per-app control | Download and upload limits you type right into the app list, a Block button on every row, wildcard paths and protocol filters |
| Whole-PC limit | One cap that all apps share, split by each app's priority, on internet traffic only unless you add the local network |
| Ask mode | An optional mode that holds back any app no rule names until you allow, block or limit it, all the time or only on metered connections |
| Usage history | Hourly or daily charts backed by a local database, with quotas and threshold alerts |
| Repeatable rules | Schedules, app groups, rules that only apply on a metered connection or networks you name, import and export, plus a scriptable command-line client |
| Local automation | A loopback REST API with keyed mutations and an explicit opt-in for remote access |
| Private defaults | Rules and history remain on the PC. VirusTotal, GeoIP, webhooks, and remote access stay off until configured. The round trip check pings 1.1.1.1 only when you start it, and the whole-PC limit does only if you tell it to follow the line. The once-a-day update check can be switched off |

## Screenshots

| Guided first run | Bandwidth history |
|---|---|
| ![OpenNetLimit first-run setup](assets/screenshots/01-first-run.png) | ![OpenNetLimit bandwidth history](assets/screenshots/03-bandwidth-history.png) |

| Rules and alerts | Focused limit editor |
|---|---|
| ![OpenNetLimit rules and alerts](assets/screenshots/06-rules.png) | ![OpenNetLimit limit editor](assets/screenshots/04-set-limit.png) |

| Full light theme | |
|---|---|
| ![OpenNetLimit light theme](assets/screenshots/05-light-theme.png) | |

## Download

Most people want the installer, the file that ends in `-setup-win-x64.exe`. It sets up the service and a Start menu entry. The ZIP holds the same build for running from a folder you pick. Both are self-contained Windows x64 builds, so you don't need to install .NET. They don't run on Arm PCs, since WinDivert has no Arm driver, and the installer says so.

[Download the latest release](https://github.com/SysAdminDoc/OpenNetLimit/releases/latest)

Every download has a SHA-256 checksum file beside it. `Get-FileHash` in PowerShell shows the checksum of the file you have.

Once a day the app asks GitHub whether there's a newer release. When there is, the status bar shows a button that takes you to it and one that says **Update**. Nothing gets downloaded until you select **Update**. Then the app gets the setup from this repository's releases, compares its SHA-256 with the one GitHub lists for that file, and opens it. Windows asks for administrator rights. A file that doesn't match is refused, and so is a version that isn't newer than yours or an address outside this repository's releases, and the app says which it was. The check proves that the file is the one GitHub holds. It can't prove who built it, because the setup isn't signed. In a terminal, `onl update` says whether there's a newer version and `onl update install` installs it.

To turn the daily check off, clear **Check for new versions** in **Settings**. Setting `OPENNETLIMIT_NO_UPDATE_CHECK=1` turns off the check, the **Update** button and `onl update` for every user on a managed PC.

### Before you install

**Can it get me banned from a game?** Nobody has reported a ban to this project, and I haven't found one that was traced to WinDivert, the driver it uses. Game makers don't publish what their anti-cheat looks for, so I can't promise anything. Some anti-cheats do refuse to run while a packet driver is loaded. [Pause for games](#pause-for-games) takes the driver out of memory before you play, and it can do that on its own for the games you list.

**Why does Windows warn me about the setup?** It isn't signed, so SmartScreen says "Windows protected your PC". Compare the file's checksum with the one beside the download first. If they match, select **More info**, then **Run anyway**. Smart App Control, which is on for some Windows 11 PCs, has no such button and blocks the setup. The only way around it is to turn it off for the whole PC, and I wouldn't do that for one app.

**Where's the official download?** Only at [github.com/SysAdminDoc/OpenNetLimit/releases](https://github.com/SysAdminDoc/OpenNetLimit/releases). There are copies of this repository under other names. I don't make those and can't tell you what's in them.

## Quick start

1. Run the setup exe and accept the administrator prompt (English, Spanish, Simplified Chinese, and Korean are supported, with optional tasks to add `onl` to `PATH` and start the UI minimized at sign-in).
2. Open OpenNetLimit from the Start menu, or leave the box at the end of setup ticked.
3. Right-click an application in the traffic list to set or remove its limit.

Changing limits and rules takes administrator rights. If the status bar says Read-only, select **Restart as administrator** next to it or at the top of the right-click menu. With Windows Administrator Protection on, the copy that opens runs as a separate hidden account, so it brings your language, theme and preferences along with it, and the start-at-sign-in switch still changes yours.

The service runs with full control of the PC, so only administrators may change its files. Setup sees to that: a new or empty folder you pick, like `D:\Apps\OpenNetLimit`, is locked before anything is copied into it. If the folder already has files in it that other accounts can change, setup says so and you pick another one. The same goes when another account can rename or replace a folder above it, since that's enough to swap the whole install, and setup names the folder and the account.

If the app says the service isn't running, select **Start service** next to that message and accept the administrator prompt. When Windows can't start it, the app shows the reason Windows gives. If the service was set to start only by hand or turned off, which some cleanup tools do, the message says so, and **Start service** sets it back to start with Windows in the same step. While the service runs, the app warns when it won't start with Windows, so limits would stop after a restart, and **Start with Windows** sets it back in one administrator prompt. `onl status` prints the same note.

The service starts with Windows. Uninstall it from Settings > Apps like any other program. Once you confirm, the uninstaller shows a box, **Also remove my rules, history and saved keys**. Leave that unchecked and your rules and traffic history stay in `%ProgramData%\OpenNetLimit`, ready for the next time you install.

From the ZIP instead: extract it to a permanent folder that no other account can change, run `./Install-Service.ps1` from an Administrator PowerShell window in that folder, then launch `OpenNetLimit.UI.exe`. A folder under `C:\Program Files` works, and so does one in your own user folder if you're an administrator. Windows lets everyone change a new folder straight under `C:\` or on a data drive, and the script refuses to install from there and names the account that could swap a file. It checks the folders above for the same thing. It copies the service to `C:\Program Files\OpenNetLimit Service`, where only administrators can change it. `./Uninstall-Service.ps1` removes the service and that copy, and keeps your rules and history. To remove those and a saved API key as well, run `./onl.exe data remove` from an Administrator prompt first. It stops the service and deletes them without asking.

### Driver trust note

OpenNetLimit loads the signed WinDivert kernel driver, so Windows requires administrator rights for the service. Microsoft Defender, Malwarebytes and Bitdefender have all flagged WinDivert. That's about what such a driver can do in any app, not about this one. [Security tools that flag the driver](docs/enterprise-driver-deployment.md#security-tools-that-flag-the-driver) has the names they show and the SHA-256 of the file to allow. Read the rest of those notes before approving the driver on a managed PC. If Windows is getting ready to block the driver, the app and `onl status` tell you while your limits still work, and [the same notes](docs/enterprise-driver-deployment.md#windows-plans-to-block-the-driver) say what to do. If antivirus quarantines `WinDivert64.sys`, the service won't start and its error names the folder the file belongs in. Restore it from quarantine, allow it, and restart the service.

The local REST API runs on HTTP.sys, the web server built into Windows, so its fixes come through Windows Update. If no script of yours uses it, turn it off in Settings or with `onl api off`. The app and `onl` keep working over the local pipe, and `onl api on` turns it back on.

Found a security hole in the service, its pipe or local API, the installer or the updater? Report it privately under **Security** > [Report a vulnerability](https://github.com/SysAdminDoc/OpenNetLimit/security/advisories/new) instead of opening an issue. Fixes go into the latest release. A bug in the driver itself belongs with [WinDivert](https://github.com/basil00/WinDivert).

## Everyday use

### Limit an application

1. Find the app in the **Applications** list on the **Real-time** tab.
2. Type a download or upload limit into its row and press Enter. A plain number is in KB/s, and `20 Mbps` or `2.5 MB/s` works too. Leave a box empty for no limit in that direction.

The rule applies right away and keeps applying after the app restarts. Clearing both boxes takes the limit off.

An app's processes share its limit, so a browser held to 1 MB/s gets 1 MB/s however many it runs. Its connections take turns, so a page still opens quickly while a big download fills the limit. If you want every process to get the full speed instead, open the rule on the **Rules** tab and turn on **Give each process the whole limit**. The list shows an app's processes as one row with their speeds added up, like `msedge (12)`, and the arrow at the start of the row opens it to show each process's own speed. When each process has the whole limit, each one has its own row.

Some launchers hand their downloads to helper programs with other names, so a limit on the launcher alone misses them. Turn on **Include programs it starts** in the launcher's rule on the **Rules** tab, and they share its limit for as long as they run, even after the launcher closes. A block covers them too. A helper with a rule of its own follows that one, and what it used before then stays in the launcher's data cap until the cap starts over. Hover over a helper in the list to see which program's rule it follows. A helper that was already running without its launcher when you made the rule is missed, so close it and let the launcher open it again.

If an app stays more than 25% over its limit for 10 seconds, its row says **Over its limit** with the speed it's really getting. That's a bug worth reporting. The **Diagnostics file** button at the bottom of the window saves the last 20 times it happened since the service started, with the network adapter the app was using.

If apps are slower than the limits you set, another tool on the PC may be holding them back. Killer's network tool, Dell SmartByte, Lenovo Vantage and cFosSpeed can all do that. `onl status` names the ones running and says where to turn them off, and so does the message after the **Diagnostics file** button saves its file.

Some programs only run other people's apps: .NET (`dotnet`), Java (`java`, `javaw`), Node.js (`node`), Python (`python`, `pythonw`), PowerShell (`powershell`, `pwsh`) and Edge WebView2 (`msedgewebview2`). Two of their processes are usually two apps that have nothing to do with each other, so each one always gets the limit to itself, a data cap's slowdown to itself, and its own share of the whole-PC limit. A 1 MB/s limit on `javaw` holds every Java app to 1 MB/s, not all of them together. That's why **Give each process the whole limit** is always ticked for these programs.

**Block** in the same row cuts the app off the network, and its limit is kept for when you unblock it. The arrow at the start of a row also shows the connections the app has open right now, with where each one goes, its protocol and how fast it's moving. **Close** ends a single TCP connection. Blocking an app closes the ones it already has open and refuses the new ones it tries, so it notices right away and doesn't sit there waiting. Right-click a row for a preset limit from 128 KB/s to 5 MB/s, Block, **Set limit** and everything else. Select several rows first to change them all at once. **Pin to top** in the same menu keeps an app above the others however the list is sorted, and both the pins and the column you sorted by are still there after a restart. The tray icon's tooltip shows the PC's download and upload speeds and counts the limits in force, and the tray lets you know when the engine stops or a data cap runs out. OpenNetLimit won't block or limit system-critical Windows processes.

Windows Update, Delivery Optimization and other Windows services run inside `svchost.exe`, so the list shows each svchost with the services in it, like `svchost (BITS)`. A limit on one of those goes on the service, so you set it from the right-click menu instead of the row, and it follows the service if Windows restarts it in another svchost. When several services share one svchost, the dialog asks which one and names the others the limit will slow too. A svchost running DNS, DHCP, RPC, the firewall, the connection sharing behind Mobile Hotspot and WSL, or another service Windows needs to stay online is never limited, and its row says why.

### Limit the whole PC

The **Whole-PC limit** card on the **Real-time** tab caps every app's traffic added together. Select **Change**, enter the download and upload speeds, and select **Set limit**. The dialog shows each speed in megabits and megabytes, so you can compare it with what your provider sells you. A 0 leaves that direction uncapped, and 0 in both turns the limit off.

It only counts internet traffic by default, so copying files to a NAS or another PC at home still runs at full speed, also when it goes over their public IPv6 address on your home network. A VPN's network doesn't count as home. Check **Count local network traffic too** if you want that capped as well. Traffic between programs on the PC itself is never counted, and traffic through a VPN counts once, not again inside the tunnel. Windows Update and other Windows services count toward it too, even the ones that have no limit of their own. Apps and services with their own limit stay under both. Changing it needs the app running as administrator.

Unlike an app's own limit, this one counts what really crosses the line, packet headers and the small replies a download sends back included. Those replies never wait, so capping your upload doesn't slow a download down. The speeds in the app are the data alone, so a line held at 10 MB/s shows about 9.6 MB/s, and less for calls and games, whose packets are small.

On a line whose speed moves around, like LTE or Starlink, check **Follow the line's speed** too. When data starts to pile up in front of a slower line, the limit drops until it doesn't, and it climbs back once the line can take more. It never goes past the speeds you set or under a fifth of them. To notice, the service sends small pings to 1.1.1.1 (Cloudflare), two a second while something downloads or uploads and one every five seconds the rest of the time. It's off until you check it, and nothing is pinged while it's off or the engine is paused.

When several apps want more than the limit allows, they split it by the **Priority** picked in each app's row. High gets four times the share Normal gets, and Normal four times what Low gets. An app using less than its share still gets all it asks for, and the rest goes to the others. Without a whole-PC limit, priority changes nothing.

To keep one app at full speed, right-click it and select **Leave out of the whole-PC limit**. The rule editor has the same choice. Its own limit still holds if it has one, and the card says how many running apps are left out. Only the speed limit leaves it out: its traffic still shows in the list and the history, and still counts toward every data cap, even one that covers all your apps.

### Ask before new apps connect

Check **Ask before new apps connect** on the Applications card, and any app that no rule names is held off the network until you decide. A small window comes up in the corner of the screen with the app's name, where it tried to go, and buttons for **Allow**, **Allow once** and **Block**, plus **Allow with limit** for a speed you type. Allow, Block and a limit each save a rule, so that app won't ask again. **Duration** says how long the rule lasts, and the next prompt starts on what you picked last. Allow once lets it through until it closes. **Later** puts the window away and the card keeps a count of the apps still waiting. A connection that's being opened keeps retrying for about 20 seconds, so a quick answer usually lets it through without the app noticing.

Some updaters run from a new temp folder every time, so a rule for one run doesn't fit the next. When a program like that is signed, the window also offers to make your answer cover the same program from the same publisher in any folder in that temp folder. Check the box and the next run won't ask, and another run of it that's already waiting goes off the list. A different program, an unsigned one, or one signed by someone else still asks.

Windows' own programs, svchost, OpenNetLimit itself and traffic that stays on the PC never wait. Turning Ask mode on, by hand or for a metered connection, doesn't cut connections that are already open, so a remote desktop session keeps going. They carry on until they close, and the app's next new connection waits like any other. A prompt nobody answers goes away after 30 minutes, or once every copy of the app has closed, and the app asks again the next time it tries. Turning Ask mode on or off and answering need the app running as administrator. It stays on through restarts.

On a phone hotspot or another data plan that costs money, check **Also ask on metered connections** instead. Ask mode then comes on within a few seconds of the connection becoming metered, the status bar says why it's on, and it goes back to how you had it once the connection isn't metered anymore. Apps you allowed stay allowed. If you turn Ask mode on or off yourself in the meantime, it stays that way. Windows decides what counts as metered, and you can turn **Metered connection** on for any network in Windows Settings. For one Windows doesn't count, a wired line with a data cap for example, press **Treat this network as metered** in OpenNetLimit's **Settings** while you're on it. It takes the network your traffic goes out on, not a VPN or a Hyper-V switch beside it, and when more than one carries your traffic it lists them so you pick. Rules for metered connections follow that too, and the status bar says you set it.

### Manage rules and alerts

The **Rules** tab lists every rule the service applies, and the box above the list filters them by program, name, group, note, profile or state. **Add rule** opens a form where you pick the app by name or full path, or a Windows service by its short name (`BITS`, `DoSvc`, `wuauserv`), then limit or block it. Type a path, or a pattern like `C:\Games\*`, and the form names the running programs it matches. You can keep a rule to certain hours and days (Friday from 22:00 to 06:00 runs until Saturday morning). **Add hours** gives it more than one stretch on those days, such as 08:00 to 12:00 and 13:00 to 17:00. You can also give it a daily, weekly or monthly data cap that blocks or slows the app once it's used up. Type the cap in MB or GB, which count in thousands the way phone plans bill (10 GB is 10,000,000,000 bytes), or in MiB or GiB, which count in 1,024s the way Windows shows file sizes. A decimal comma works as well as a point, and the list shows what's used in the cap's own unit. A monthly cap can start over on your plan's billing day instead of the 1st: pick it under **Resets on day**. Once a fifth of the period has gone by, the list also says that the cap will last at this pace, or the day it would run out. The cap keeps counting through restarts and reboots. It counts only what the app uses during the rule's hours, so a cap from 08:00 to 24:00 suits a plan with free nights, and a cap on an **Internet only** rule leaves out copies to your NAS. A rule can carry a note, under **Name, group, note and profile** in the form, so you still know in six months why it's there. Turning a rule off keeps it for later, and turning it back on starts its data cap over. **Undo** brings back one you deleted, with the data it had already used. The **Matched** column counts the connections each rule has decided and says when the last one was, so a rule that never catches anything stands out. A rule on a program's full path shows **Program not found** once that file is gone, and **Remove missing** deletes all of those at once, with one **Undo** for the lot. A path with a wildcard, on a network folder or on a drive that isn't plugged in never counts as gone. The **Connections** section narrows a rule to some of the app's traffic, such as one address range, a protocol, or remote ports written like `443`, `27015-27050` or `80, 443, 8000-8100`. Pick **Internet only** there and a backup app can be slow to the cloud and still copy to your NAS at full speed. **Local network only** does the opposite. You can also name a domain there, such as `*.example.com`. A browser with secure DNS on looks names up privately, so the rule goes by the name an HTTPS connection starts with instead. HTTP/3 (QUIC) connections carry the same name in their first packets, so they're covered too. Sites that use Encrypted Client Hello aren't, since they show their provider's name in place of their own. Turn secure DNS off in the browser to cover them, or use the rule without a domain. When several sites share one address, the HTTPS name tells them apart, except for sites with Encrypted Client Hello: those go by what the lookup said, so a rule on one of them can reach the others. The same goes for a name that's an alias (CNAME) of another, so a rule on `gist.github.com` leaves `github.com` alone. A block on such an address lets the connection open and stops it once the HTTPS name shows. The rule's **State** says so when its app opens connections without a name and none has matched yet. The form's **Networks** section keeps a rule to a metered connection, to networks you name, or both, and **Add current network** fills in the one your traffic goes out on, not a VPN or a Hyper-V switch beside it. When more than one carries your traffic, it lists them so you pick. The rule turns on a few seconds after the PC's traffic starts going out on one of them and off a few seconds after it stops. A hotspot that's connected beside Ethernet but carries nothing doesn't count, since Windows sends everything over the connection with the lower route metric. The same goes for the metered list and a profile's networks.

**Limit Windows downloads**, above the list, keeps a big update from ruining a call. Type a speed, and Windows Update, Delivery Optimization, BITS, the Microsoft Store and OneDrive each get a rule at that speed. A service that isn't on your PC is skipped, and the app says which. The rules share a group called **Windows downloads**, so **Undo** takes them all back at once, and **Turn off group** switches off every rule in the selected one's group until you turn it back on. Use the button again to change the speed.

**Profile** at the top switches between named sets of rules. You pick one by hand, or list the programs and networks that turn it on, such as a game or the office Wi-Fi. A profile can have its own whole-PC limit too. While it's active, select **Change** on the **Whole-PC limit** card and check the box that keeps the limit to that profile. The usual limit comes back when a profile without its own takes over.

**Export** saves your rules to a JSON file and **Import** loads one, on this PC or another. Import also reads the `rules.json` the service keeps in `%ProgramData%\OpenNetLimit`, which it saves every time a rule changes. The alerts list under the rules tells you when an app, or every app, goes over a speed you pick. Changing rules or alerts needs the app running as administrator.

To move everything to another PC, use **Back up** in **Settings**. It saves one file with your rules, alerts, profiles, whole-PC limit, auto-pause list, Ask mode and metered networks. **Restore** there replaces what the PC has with what's in the file. It checks the whole file first, then says how many rules, alerts and profiles there are now and were before, with **Undo** beside it. Your API and VirusTotal keys, webhook addresses and traffic history are never in the file.

### Check traffic history

Open **History**, pick an app or keep **All apps**, then switch between the last 24 hours, 7, 30 and 90 days, and 12 months. The line under the title says how much of it went over the internet and how much stayed on your local network, so a backup to a NAS doesn't look like internet use. The speeds at the top of the window are kept apart the same way. History from before the app told the two apart still shows, marked as not split. With a VPN on, an app and the VPN's own program each show what went through them, and the totals count it once. **Export** saves what the chart shows as a CSV file with times in your time zone. Data stays in `%ProgramData%\OpenNetLimit\traffic.db`. What one program on the PC sends to another, like a web server you're testing, shows in the app's speed. It isn't added to its totals, the history or a data cap, since none of it left the machine.

History is kept for 90 days unless you change that in **Settings**. The hour-by-hour detail can stay from 30 to 365 days. Daily totals take far less room and can stay from 90 days to always, and once they're kept longer than 90 days, **12 months** can be picked. If you choose to keep less, a line in the app says what will be removed and when, and **Undo** puts it back until then.

### Pause for games

Some kernel anti-cheat systems, Riot Vanguard and Call of Duty's Ricochet among them, won't run while any packet driver is loaded. Right-click the tray icon and choose **Pause for games**. Filtering stops and the WinDivert driver unloads. A notification tells you when nothing from OpenNetLimit is left loaded. If another program has WinDivert open too, the notification names it, and the driver unloads on its own once that program closes. Choose **Resume** when you're done playing. If that other program is still holding the driver, it stays paused and tells you why. Both need the app running as administrator, the same as changing a rule. Stopping the OpenNetLimit service (from Services, or `sc stop OpenNetLimit`) unloads the driver too, and starting it loads the driver again. If another program still has WinDivert open then, the service leaves the driver loaded, since stopping it would keep that program and the next start from opening it until the program closes.

The **Pause** button in the main window asks how long. **For 15 minutes** and **For 1 hour** resume by themselves, and the status line says when. **Until I resume** waits for you. A pause ends when the service restarts, a timed one too. Check **Stay paused after restart** to keep it paused through reboots until you resume. Vanguard can still ask for a restart if it saw the driver before you paused. Turn on **Stay paused after restart** first, then restart Windows, and the driver won't load at all.

To skip the clicking, open **Settings** and list your games under **Pause while any of these programs runs**. Filtering then stops when one of them starts and comes back once the last one closes.

### Make the text bigger

**Settings** has a **Text size** of 100%, 115%, 130% or 150%. Rows, buttons and dialogs grow along with the words. Until you pick one, the app uses the closest to the text size in Windows' own **Accessibility** settings. On a small screen the main window scrolls when the bigger text doesn't fit.

### Keep the speeds in sight

Right-click the tray icon and choose **Speeds on top**, or tick **Show the speeds in a small window that stays on top** in **Settings**. A small window with the PC's download and upload speeds then sits above your other windows, in the same units and text size as the main one, and it never takes the keyboard from the program you're typing in. Drag it wherever you like and it opens there next time. Its own **X** or the same tray item closes it. If it's still open when you quit, it comes back at the next start. It stays off until you turn it on.

### Use the command line

```powershell
./onl.exe status
./onl.exe snapshot
./onl.exe rules add --process steam.exe --download 8192 --upload 1024
./onl.exe rules add --service DoSvc --download 1024
./onl.exe rules add --process zoom --action Allow --priority High
./onl.exe rules add --process steam --download 512 --metered-only
./onl.exe rules add --process backup --upload 1024 --scope Internet
./onl.exe stats top --days 7 --limit 10
./onl.exe stats daily --process steam --csv
./onl.exe pc-limit set --download 1024
./onl.exe connections open --pid 1234
./onl.exe ask on
./onl.exe metered add
./onl.exe selftest
./onl.exe pause --stay-paused
./onl.exe resume
./onl.exe auto-pause add VALORANT-Win64-Shipping
./onl.exe profile use Gaming
./onl.exe diagnose
./onl.exe api-key set --generate
```

`selftest` limits the CLI itself for a few seconds and tells you whether the limit held. `pause` exits with code 2 when another program keeps the driver loaded, and says which one. A change that's in force but couldn't be saved exits with code 2 too, and says why. Over REST they're `POST /api/v1/engine/pause?stay=true` and `POST /api/v1/engine/resume`. `--download` and `--upload` take KB/s, or a speed with its unit like `20Mbps` or `2.5MB/s`. With `pc-limit set`, `--include-lan` counts the local network too, and `pc-limit off` turns it off. Plain `ask` lists the apps waiting in Ask mode, and `ask answer <id> allow` (or `once`, `block`, `limit --download 512`) answers one. `ask metered on` turns Ask mode on by itself whenever the connection is metered. `--csv` prints hourly or daily stats as CSV for a spreadsheet. `diagnose` saves a zip to attach to a bug report, with keys, secrets, user names, email addresses and remote addresses taken out. `--metered-only` and `--network "Home WiFi"` (repeat it for more) keep a rule to a metered connection or to the networks you name. In a prompt run as administrator, changes work without setting up an API key. `api-key set` keeps a key for your scripts where only the service can read it. Add `--generate` and it makes one and shows it once. `api-key clear` removes it. `virustotal-key set` and `virustotal-key clear` do the same for the key OpenNetLimit looks programs up on VirusTotal with. `data remove` stops the service and deletes your rules, history, settings and saved keys.

See the [CLI and REST API guide](docs/automation-api.md) for authentication, remote access, and the complete endpoint list.

## Build from source

You need the .NET 10 SDK on Windows.

```powershell
dotnet restore
dotnet build OpenNetLimit.sln -c Release
dotnet test OpenNetLimit.sln -c Release
./scripts/build-release.ps1
```

`build-release.ps1` also builds the installer, which needs [Inno Setup](https://jrsoftware.org/isinfo.php) 7.1.1 or newer. Pass `-SkipSetup` to build only the ZIP. Everything lands in `artifacts`, which is emptied first. To build somewhere else, pass a new folder with `-OutputDir`. For a release, `-Publish -NotesFile <notes.md>` puts the build on GitHub as `v<version>`: it refuses unless that tag is on origin and points at HEAD, attaches the setup, the ZIP and both `.sha256` files to a draft, checks them there, and only then publishes it. It needs `gh`, signed in. After that, `./scripts/winget-manifest.ps1` writes the release's winget manifests to `artifacts\winget`, with the setup's address and SHA-256 read from GitHub, ready for `winget validate --manifest <folder>`.

The `packages.lock.json` files hold the version and hash of every package. After you change a package version, run `dotnet restore` and commit the lock files it updated.

To see what the engine costs on your PC, run the loopback benchmark once with the service stopped and once with it running.

```powershell
dotnet run --project tools/OpenNetLimit.Bench -c Release
```

The screenshot script works on separate Windows desktops and never switches away from the one you're using.

```powershell
./scripts/capture-marketing.ps1
```

## Translating

The app ships in English, Spanish, Simplified Chinese and Korean. A new language is one file with the app's text, one line of code, and the setup's own few sentences. French (`fr`) stands in for yours here.

1. Copy `src/OpenNetLimit.UI/Resources/Strings.resx` to `Strings.fr.resx` in the same folder. The middle part is the language's culture name, like `fr`, `pt-BR` or `zh-Hant`.
2. Translate every `<value>`. Keep placeholders like `{0}` and `{1:N0}` exactly as they are, and leave the `name` attributes alone.
3. Add the same code to `CultureOrder` in `src/OpenNetLimit.UI/Services/LocalizationManager.cs`.
4. In `installer/OpenNetLimit.iss`, add a line under `[Languages]`, like `Name: "french"; MessagesFile: "compiler:Languages\French.isl"`. Then copy each `english.` line under `[CustomMessages]` and `[Messages]`, start the copy with `french.` and translate it. Keep `%1`, `%n` and `%%ProgramData%%`. Inno Setup comes with the rest of the setup's text in many languages. If yours isn't one of them, put its `.isl` file in `installer/Languages`, where Simplified Chinese has one.
5. Check it:

   ```powershell
   dotnet test OpenNetLimit.sln -c Release --filter "FullyQualifiedName~LocalizationManagerTests|FullyQualifiedName~InstallerTextTests"
   ```

   `EveryString_HasATranslationWithTheSamePlaceholders` fails when the app has a missing string or a changed placeholder, and `EveryText_IsThereInEveryLanguage_WithTheSamePlaceholders` does the same for the setup. Both name the file and the string.
6. Close OpenNetLimit if it's running, then start your build in that language:

   ```powershell
   $env:OPENNETLIMIT_UI_CULTURE = 'fr'
   dotnet run --project src/OpenNetLimit.UI -c Release
   ```

   The variable counts for that window only and doesn't change the language you use day to day. Without it, open **Settings**, pick yours under **Language** and select **Save**.

Pick one word for each thing the app does and use it everywhere, in the app and in the setup. Simplified Chinese does it like this, and puts the name of a button or a tab in 「」:

| English | Simplified Chinese |
|---|---|
| limit | 限速 |
| block | 封禁 |
| allow (the rule) | 放行 |
| whole-PC limit | 全机限速 |
| data cap | 流量上限 |

Pull requests for new languages, and for better wording in the ones there are, are welcome.

## How it is put together

| Project | Responsibility |
|---|---|
| `OpenNetLimit.UI` | WPF dashboard, history, rule editing, localization, and theme support |
| `OpenNetLimit.Service` | Background engine, local storage, named-pipe IPC, and REST API |
| `OpenNetLimit.Engine` | WinDivert interception, flow tracking, and packet scheduling |
| `OpenNetLimit.CLI` | Scriptable access to status, rules, history, groups, and quotas |

Persistent state lives in `%ProgramData%\OpenNetLimit`. The service locks that folder when it starts, so any user of the PC can read what's in it but only administrators can change it. The `plugins` folder in it is the exception. Only administrators and the system can read that one, because a webhook's address works like a password. A file another account put there gets renamed to end in `.untrusted` and isn't used, apart from a GeoIP database or a webhook manifest, which stay. The UI talks to the service over a local named pipe. Any local user can read from it, and changing rules takes administrator rights. Connections to it from other PCs are closed. The UI and `onl` check that the pipe belongs to Windows or an administrator before they send anything, so a program that takes the pipe's name while the service is stopped gets nothing, and they say which program it is. `onl` does the same with the REST API's port before it sends your API key there. A service you run from source has to run as administrator for them to talk to it.

## Documentation

- [CLI and REST API](docs/automation-api.md)
- [Driver trust and enterprise deployment](docs/enterprise-driver-deployment.md)
- [Translating the app](#translating)
- [Third-party notices](THIRD-PARTY-NOTICES.txt)
- [Changelog](CHANGELOG.md)

## Brand archive

Earlier logo and artwork concepts are kept in [`assets/brand/concepts`](assets/brand/concepts), [`assets/marketing/concepts`](assets/marketing/concepts) and [`assets/concepts/2026-09-12-readme-hero`](assets/concepts/2026-09-12-readme-hero). The `selection.json` in the first folder names the approved app icon. Production artwork lives in `assets/brand`, `assets/marketing` and `src/OpenNetLimit.UI/Assets`.

## License

OpenNetLimit is released under the [MIT License](LICENSE). WinDivert and other bundled components retain their own licenses, which are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
