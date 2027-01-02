# CLI and REST API

OpenNetLimit exposes a command-line client and a small HTTP API. Both talk to the background service. The API listens only on `http://127.0.0.1:47719/` unless remote access is explicitly enabled.

## Command-line client

The release ZIP includes `onl.exe`.

```powershell
./onl.exe status
./onl.exe snapshot
./onl.exe processes
./onl.exe rules list
./onl.exe rules add --process steam.exe --download 8192 --upload 1024
./onl.exe rules add --service DoSvc --download 1024
./onl.exe rules add --process zoom --action Allow --priority High
./onl.exe rules add --process steam --download 512 --metered-only
./onl.exe rules add --process onedrive --upload 256 --network "Home WiFi" --network "Network 2"
./onl.exe rules add --process game --action Block --protocol Udp --port 3478 --duration 2h
./onl.exe rules add --process chat --upload 128 --domain "*.example.com" --publisher "Chat Inc."
./onl.exe rules explain --process steam
./onl.exe rules remove <rule-id>
./onl.exe rules export > rules.json
./onl.exe rules import rules.json --replace
./onl.exe backup setup.json
./onl.exe restore setup.json --preview
./onl.exe stats hourly --process steam.exe --hours 24
./onl.exe stats daily --process steam --days 30 --csv
./onl.exe stats top --days 7 --limit 20
./onl.exe pc-limit
./onl.exe pc-limit set --download 1024 --upload 256 --include-lan
./onl.exe pc-limit off
./onl.exe pc-limit suggest
./onl.exe pc-limit check
./onl.exe history
./onl.exe history set --daily 365
./onl.exe history set --hourly 30 --daily keep
./onl.exe connections open --pid 1234
./onl.exe ask on
./onl.exe ask
./onl.exe ask answer <prompt-id> limit --download 512
./onl.exe metered add
./onl.exe metered add "My phone"
./onl.exe profile add Gaming
./onl.exe profile use Gaming
./onl.exe auto-pause add VALORANT-Win64-Shipping
./onl.exe auto-pause off
./onl.exe pause --for 1h
./onl.exe selftest
./onl.exe diagnose
./onl.exe api-key set --generate
./onl.exe api-key clear
./onl.exe virustotal-key set
./onl.exe virustotal-key clear
```

`--download` and `--upload` take a whole number of KB/s, or a speed that says its unit, like `20Mbps`, `2.5MB/s` or `800kbps`. A capital `B` means bytes and a small `b` means bits. `20mb` and `20MBPS` could mean either, so they're refused with an error that says how to write it. Thousands separators are refused too: write `1500`, not `1,500`. The REST API takes bytes per second. Rule actions accept `Limit`, `Block`, or `Allow`. A process name works with or without `.exe`, so `steam` and `steam.exe` are the same rule.

`onl` uses everything you type or does nothing. An option a command doesn't have, one with no value after it, one given twice (only `--network`, `--program` and `--hours` repeat) or a stray word ends in an error and exit code 1, so a mistyped `--port` can't leave you with a rule on all of an app's traffic. Put quotes around a value with spaces in it.

A change that's in force but couldn't be saved ends in a warning on stderr that names the file, and exit code 2. A restart loses that change. The app shows the same in place of its usual confirmation, and keeps it above the tabs until a later save works.

`--service` takes a Windows service's short name (the one `sc query` and Task Manager's Services tab show, like `BITS`, `DoSvc` or `wuauserv`) in place of `--process`. Give one of them, never both. The rule follows the service into whichever `svchost.exe` Windows runs it in. When the svchost holding it also runs a service Windows needs to stay online (DNS, DHCP, RPC, the firewall and the like), the rule is kept but nothing in that svchost is limited. A rule on `svchost` by name, or on one of those networking services, is refused with the reason.

A rule covers all of an app's traffic unless you narrow it:

- `--scope Internet` for internet traffic only, or `--scope Local` for the local network only: private, link-local and multicast addresses, IPv4 and IPv6. It's the same split the whole-PC limit makes, so a private address reached through one of Windows' own VPNs counts as internet, and traffic that stays inside the PC is on neither side. In the API that's `trafficScope` (`"All"` or `0`, `"Internet"` or `1`, `"Local"` or `2`), and it's `"All"` when you leave it out
- `--protocol Tcp` or `--protocol Udp`
- `--ip` with an address or a range like `10.0.0.0/8`, and `--port` with remote ports: one (`443`), a range (`27015-27050`) or a list of both (`"80,443,8000-8100"`). PowerShell splits a list at its commas unless it's in quotes
- `--domain` with a name like `example.com`, or `*.example.com` for everything under it. A connection keeps the name it was opened with for as long as it's in use, a pause included. When the lookup went by unseen, as it does from a browser with secure DNS on, the name comes from the TLS hello the connection starts with. It does too when lookups gave the address more than one name, an alias (CNAME) included, as they do for many sites behind one CDN address, so the rule goes by the site the connection is for. A block there lets the connection open and stops it at the hello. A QUIC (HTTP/3) connection's first packets carry the same hello and are read the same way. Encrypted Client Hello isn't covered, so turn secure DNS off in the browser for that
- `--country` with two-letter codes, like `US,DE`. It needs GeoIP turned on (see [Service settings](#service-settings))
- `--publisher` with the name on the program's signature. The rule then skips a program with the same file name that somebody else signed, or nobody did

With `--scope`, a data cap counts only the traffic on that side of the network. The other filters don't narrow what a cap counts: on a rule for one port, protocol, address, domain or country it still counts all of the app's traffic.

`--duration` ends the rule that long from now: `15m`, `2h`, `1d12h`, up to 365 days. The Rules tab lists it as Expired until you turn it back on or delete it. `--profile` keeps the rule to one profile, `--group` files it under a group and `--name` gives it a label. `--note "Until the new router comes"` keeps the reason with the rule, up to 500 characters. In the API that's `note`, and it goes through export and import with the rest.

`--hours 08:00-12:00` keeps the rule to those hours, in the PC's own time. Give `--hours` again for more of them, so `--hours 08:00-12:00 --hours 13:00-17:00` leaves lunch alone. `--days "Mon,Tue,Wed"` keeps it to those days, and every one of its hours goes by the same days. For other hours on the weekend, add a second rule.

Profiles are named sets of rules you switch between. A rule with a profile applies only while that profile is active, and a rule without one always does. `profile list` shows them, `profile add` makes one, `profile use` switches right away and `profile delete` removes one. `Default` can't be deleted.

A profile can also switch on by itself. `profile when` lists the programs and networks for it:

```powershell
./onl.exe profile when Gaming --program steam --program cod
./onl.exe profile when Work --network Office
./onl.exe profile automatic
```

`Gaming` is then active while `steam` or `cod` runs, from within about 2 seconds of the program starting. When the last of them closes, the earlier profile comes back. If several match, a program wins over a network, and then the profile higher in the list. Program names are the ones auto-pause takes, and network names are the ones Windows shows. A list you don't give stays as it is, and `--clear` empties it.

A profile you pick with `profile use` stays until `profile automatic`, whatever starts or connects. In the app that's **Automatic** in the profile list, and the status bar says what chose the profile.

`./onl.exe profile pc-limit Gaming --download 2048` gives a profile a whole-PC limit of its own. It takes the place of the one from `pc-limit set` while `Gaming` is active, and that one comes back when another profile takes over. The speeds work like they do in `pc-limit set`, and 0 both ways means no limit while the profile is active. `--clear` takes the profile's own limit away. `pc-limit` always shows and changes the usual one, and says so when the active profile has its own.

`auto-pause` watches for games whose anti-cheat won't run beside a packet driver. While a program on its list is open, filtering stops and the driver unloads, and it comes back once the last of them closes. Plain `auto-pause` shows the list, `add` and `remove` take one program, `set` replaces the list with the names you give it, separated by commas, and `clear` empties it. `off` keeps the list for later. A name that can't be a program is refused and the list stays as it was.

`./onl.exe pause` stops filtering and unloads the driver until `resume`. `--for 15m`, `--for 1h` or `--for 45` (minutes, up to a day) makes it resume by itself after that long, and `onl status` then notes when, in this PC's time. A service restart before then ends it like any pause. `--stay-paused` keeps a pause until `resume` across restarts, so it doesn't go with `--for`. When a timed pause runs out while a game on the auto-pause list is open, it goes over to auto-pause and resumes once the game closes. Pausing again replaces the pause in force, and `resume` ends a timed one early.

`./onl.exe pc-limit set` caps every app's traffic added together. A direction you leave out isn't capped, and it counts only internet traffic unless you add `--include-lan`. Traffic that never leaves the PC isn't counted either way. `pc-limit off` turns it off, and plain `pc-limit` shows what's set. Like `rules add`, it needs `OPENNETLIMIT_API_KEY` or a prompt run as administrator (see below).

A whole-PC limit keeps calls smooth when it sits a little under your line's real speed. `pc-limit suggest` shows the highest speed in the traffic history each way and 90% of it. The history keeps the highest internet speed of each day, averaged over about 10 seconds, and skips a direction while the whole-PC limit is holding it. A direction with nothing recorded says 0, so run a big download first. That speed and the limit itself count packet headers and bare acknowledgments. Everything else, `GET /api/v1/snapshot` and app limits included, counts the data alone.

`pc-limit check` measures how long a round trip takes with the line quiet, then waits for you to start a download from the internet and measures again. Copying from another PC on your network doesn't count. It sends about 40 small pings to 1.1.1.1 (Cloudflare) and nothing else, and only when you run it. If the second time is much longer, a limit will help. It has to run on the PC the service is on.

`pc-limit set` with `--follow-line` lowers the limit while the line is slower than it, and raises it again after, up to the speeds you gave and never under a fifth of them. While it's on, the service pings 1.1.1.1 (Cloudflare) twice a second when something downloads or uploads and every five seconds when nothing does. It's off unless you ask for it, and then nothing is pinged. `onl status` shows it as `followingLine`, with the server and the limit in force right now. Each `pc-limit set` replaces the whole limit, so leaving `--follow-line` out turns it off.

`./onl.exe history` shows how long traffic history is kept, and `history set` changes it: `--hourly` for the traffic hour by hour, 30 to 365 days, and `--daily` for each app's daily totals, from 90 days up to 3650, or `keep` to keep them for good. One you leave out stays as it is, and both are 90 days until somebody changes them. What's older is removed an hour after the service starts and once a day after that. Keeping less removes nothing until the next of those, which is then at least 10 minutes away. `onl` prints when that is and the command that puts the setting back. Hourly traffic can take up to 24 times the room of daily totals, and `traffic.db` doesn't get smaller after a cleanup. New history fills the space that was freed.

`--priority Low|Normal|High` sets how an app shares the whole-PC limit once traffic fills it. Apps that want more than the limit allows split it by weight: High gets four times what Normal gets, and Normal four times what Low gets. An app alone, or one using less than its share, gets what it asks for, and with no whole-PC limit set priority changes nothing. It works on Limit and Allow rules, so an Allow rule with a priority sets the share without limiting the app. In the API the field is `trafficPriority` (`"High"` or `1`, `"Normal"` or `0`, `"Low"` or `-1`). It's a different thing from `priority`, which is the order rules are tried in.

`--skip-pc-limit` leaves an app out of the whole-PC limit, so it runs at full speed while the others split the limit without it. The rule's own speeds still hold, and the traffic still counts toward every data cap. It works on Limit and Allow rules, so `rules add --process game --action Allow --skip-pc-limit` does only that. In the API that's `"skipPcLimit": true`, which is `false` when you leave it out. On a rule with a connection filter it leaves out just the connections the rule matches.

All the processes of a program share its limit, and a used-up data cap's slowdown. A rule on a folder gives each program in it the limit once. `--each-process` gives every process the whole limit to itself, and a share of its own of the whole-PC limit. In the API that's `"limitEachProcess": true`, which is `false` when you leave it out. A rule with a connection filter (`--ip`, `--port`, `--domain` and so on) has one limit for everything it matches, with or without it.

Programs that only run other apps never share, whatever `limitEachProcess` says: `dotnet`, `java`, `javaw`, `node`, `python`, `pythonw`, `powershell`, `pwsh` and `msedgewebview2`. Each of their processes gets the limit, the slowdown and a share of the whole-PC limit to itself. To hold all of them to one total, give the rule a connection filter, such as `--protocol Tcp`.

`--include-children` makes a rule cover the programs its program starts too, like the helpers a game launcher downloads with, and the ones those start. They share its limit and count toward its data cap for as long as they run, even after the program that started them closes. One with a rule of its own follows that rule instead, and what it used until then stays in the data cap for the rest of the period. In the API that's `"includeChildren": true`. It's `false` when you leave it out, and a rule on a service, `explorer.exe`, `services.exe` or another part of Windows that starts everything else can't have it. The service checks who started what twice a second, and only while a rule asks for it. For a program that starts another and closes in between, it goes by what Windows reports about each start, which can take a second or two to reach what it started. If Windows can't open another event trace session, those are missed. A program that was already running when the rule was made gets no limit from it if the one that started it had closed.

`rules explain --process steam` says which rule decides for a program right now, and why each other one doesn't: it's off, it's waiting for its hours, it's for another network, or another rule covers everything it would. A program that runs from two folders gets an answer for each. Give a full path to ask about one of them, up to 1024 characters. A program that follows the rule of the one that started it says so, as in `Follows the rule for steam, which started it`, and in the API that's `startedBy`. While the engine is paused nothing is limited or blocked, and the answer says so first, then which rule would decide once it resumes. Asking doesn't check who signed a file: the service does that once the program runs, and until then a rule with a publisher says `Not signed by Chat Inc., or not checked yet`.

When a rule's program is now signed under another name by the same organization, as Windows Defender went from `Microsoft Windows Publisher` to `Microsoft Windows`, the answer says `Now signed as Microsoft Windows`. In the API its `state` stays `OtherPublisher` and `newPublisher` has the new `name` and `organization`. The rule matches only the old name until you move it, with **Update publisher** on the **Rules** tab or a `PUT` of the rule with the new `publisherFilter`. The service checks the signature then and keeps its organization in `publisherOrganization`. A rule made before this version has none, so it adds `(name change unconfirmed)`.

A used-up data cap counts wherever its rule is in the list. One that blocks decides over every other rule on the program. One that slows it down decides when its speed is lower than the first rule's both ways. When it's lower one way only, that rule still decides and the cap holds just that way. The answer says so, as in `Decided by "Daily cap" (limit): At most 10.0 KB/s, data cap used up`. In the API `decidingRule` is the id of the rule with the cap, and its `state` under `rules` is `DataCapBlocks` or `DataCapSlows`. The slowdown is in that rule's `quota.throttleBytesPerSecond`.

`rules missing` lists the rules whose program isn't on this PC any more, as JSON like `rules list`: it was uninstalled, or an update moved it to a new folder. `rules remove --missing` removes them all. Only a rule on one full path can be on the list, and only when its file is gone from a fixed drive that's there. A rule by name or with a wildcard or a publisher, one on a network or removable drive, and one on a drive that isn't plugged in are left alone. Both look at this PC's own drives, so run them on the PC the rules are for.

`--metered-only` and `--network <name>` make a rule follow the network. With `--metered-only` it applies only while Windows counts the PC's connection as metered, which is "Metered connection" turned on for that network in Settings, a data plan with a cost, or roaming. `--network` takes a network's name as Settings shows it (a Wi-Fi name, or `Network 2` for a wired network nobody renamed), and the rule applies only while the PC is connected to it. Give `--network` once per network and put a name with spaces in quotes. A name is taken whole, so one with a comma in it works. Case doesn't matter. With both, the connection has to be metered and on one of those networks. Off its network the rule stays turned on but does nothing, the same as outside its schedule, and it takes effect within about 5 seconds of joining and lets go within about 5 seconds of leaving. A data cap on such a rule counts only what the app used while the rule applied. Until the service has read the network once, these rules wait. `onl status` shows what it read under `network`: `metered` and `networkNames`. The service gets both from Windows' network list, which isn't behind location access, so this works with location turned off.

`./onl.exe metered add` counts the network this PC's traffic goes out on as metered even when Windows doesn't, and `metered add "My phone"` does it for one by name. Without a name it leaves out a VPN, a Hyper-V switch or a second adapter beside it. When more than one network carries the traffic, it lists them and exits 1, so you run it again with the name. From then on `--metered-only` rules and `ask metered` treat it as metered, within about 5 seconds of joining it, until you leave. `metered remove` takes the same names, or none for every network you're connected to, and plain `metered` shows the list. While the PC is on one of them, `onl status` says you set it: `network.meteredByUser` has the name, and there's a note on stderr. The field isn't there otherwise. Changing the list needs `OPENNETLIMIT_API_KEY` or an administrator prompt.

`./onl.exe backup setup.json` saves the whole setup to one file, and `restore setup.json` puts it back, on this PC or another. It holds the rules, the alerts, the profiles with what switches them and their own limits, the whole-PC limit, auto-pause, Ask mode and the metered networks. API and VirusTotal keys, webhook addresses and history aren't in it. It does name your apps and networks, so look through it before you share one. Restoring replaces each of those with what's in the file, and everything is checked first, so a mistake anywhere in it changes nothing. The answer has the counts `before` and `after`, and `restore setup.json --preview` gives the same answer without changing anything. A section you take out of the file stays as it is on the PC. A file from `rules export` still goes through `rules import`. `restore` needs `OPENNETLIMIT_API_KEY` or an administrator prompt.

`./onl.exe connections open` lists the connections open right now as JSON: protocol, local and remote address and port, the name the PC looked the remote address up by when it did, bytes each way and when the connection opened. Add `--pid` for one process. `connections close --pid 1234` closes that process's TCP connections, and `--local-port` picks one of them. Both ends are told, and the program is free to connect again. A block does the same to the connections it finds open. An IPv6 connection nothing has moved on since the engine started closes when its next packet goes by.

`./onl.exe ask on` turns on Ask mode. A program no rule names is held off the network until it gets an answer, and plain `ask` lists what's waiting with each prompt's id. Its packets are dropped meanwhile. Connections already open when Ask mode comes on, by hand or for a metered connection, keep going until they close, and the program's next new one is held like any other. A connection it's opening keeps retrying for a while (about 20 seconds for TCP), so one answered by then goes through. `ask answer <id>` takes `allow`, `block` or `limit` (with `--download`, `--upload` or both), each of which saves a rule on the program, or `once`, which lets the running program through until it exits and saves nothing. Windows' own programs, svchost, OpenNetLimit itself and traffic that stays on the PC are never held. A prompt nobody answers goes after 30 minutes, or once no copy of its program is running, and the program asks again the next time it tries. Turning Ask mode on or off, and every answer, needs `OPENNETLIMIT_API_KEY` or an administrator prompt. Ask mode stays on across restarts, and a service that couldn't load its rules won't turn it on, since every program would be held.

A prompt's `suggestedWildcardPath` is a path that still fits the program's next version, or `null`. For a signed program in a temp folder it's the same file name in any folder there, as in `C:\Windows\Temp\*\setup.exe`, since updaters often run from a new place in it each time. Each `*` stands for one folder, so another program from the same publisher still asks. Answer over the API with `"useWildcardPath": true` and the rule uses that path, along with the prompt's `verifiedPublisher` when there is one. An unsigned program in a temp folder gets no suggestion.

`./onl.exe ask metered on` also turns Ask mode on by itself, within 5 seconds of the connection becoming metered, and `ask metered off` stops that. When the connection isn't metered anymore, Ask mode goes back to how you had it. Changing it by hand while the connection is metered wins: off lasts until the next metered connection or the next start of the service, and on lasts until you turn it off. It needs the same key or administrator prompt.

`./onl.exe selftest` checks that limits work on this PC. It puts a 256 KB/s upload limit on itself (pick another speed with `--limit`, like `--limit 512` or `--limit 4Mbps`), sends data to itself over loopback, and removes the rule when it's done. It prints PASS and exits 0 when the rate held at the limit and came back after the rule was removed. It needs `OPENNETLIMIT_API_KEY` or an administrator prompt because it adds a rule. What it printed is kept in `%LOCALAPPDATA%\OpenNetLimit\last-selftest.txt` for `onl diagnose` to pick up.

`stats hourly` and `stats daily` print CSV instead of JSON with `--csv`, one row per process and hour or day: `process_name,period,bytes_received,bytes_sent,internet_received,internet_sent,local_received,local_sent`. It's UTF-8 without a byte order mark, and a name that starts with `=`, `+`, `-` or `@` gets a leading `'` so a spreadsheet shows it as text instead of running it as a formula. Over REST it's `?format=csv` on `/api/v1/stats/hourly` and `/api/v1/stats/daily`.

A history read doesn't wait for a save that's stuck behind another program holding `traffic.db`, such as a database browser. If that program has the file locked even for reading, the stats calls and `pc-limit suggest` answer within a second with the reason, `503` over REST, and the traffic counted meanwhile is saved once the file is free.

All three `stats` commands split each total into `internetBytesReceived`, `internetBytesSent`, `localBytesReceived` and `localBytesSent`. Local means the local network, like a NAS or a printer. Traffic from before the app told the two apart stays in the totals only. The four are `null` (empty in CSV) for a period that has nothing else, and one that holds some of both has a total larger than the four add up to. The day you update isn't split either. Without a program name, hourly and daily stats count what went through a VPN once, while `top` lists it under the app and again under the VPN's own program. In history from before the app could tell, it's in the totals twice.

`./onl.exe diagnose` saves a zip to attach to a bug report. It holds the version, the Windows build with its update number, whether Memory Integrity is on, which mode the Windows Driver Policy is in, the antivirus products Windows knows about, the .NET version, how the service and the WinDivert driver are set up and whether they're running (`sc query` and `sc qc`), the size and SHA-256 of each WinDivert file, the service's last 50 warnings and errors from the Application event log, what Windows' Code Integrity log says about `WinDivert64.sys` (the name of the policy that blocked it included, and whether it was OpenNetLimit's copy of the file), what the last `onl selftest` printed, the service status with the last 20 times a limit didn't hold, the whole-PC limit, a count of rules by kind, `last-error.txt`, and the service's `alerts.json`, `quotas.json`, `pc-limit.json`, `ask-mode.json` and `history.json`. A part it can't read is left out and listed under `warnings` in `manifest.json`, and `onl` prints those as notes. API keys, tokens, passwords, webhook addresses, email addresses, remote addresses, network names (whether the connection is metered stays), the PC's name, and the names, profile folders and SIDs of every account on it are taken out first. An account's name on its own, away from its domain or a path, stays, since it can be an ordinary word like `service`. App names, paths and `rules.json` stay out unless you add `--include-apps`. The zip goes in the current folder as `opennetlimit-diagnose-<time>.zip`, or wherever `--output <file.zip>` says, replacing a file already there. It also prints the Windows Driver Policy's mode as Windows reports it with `CiTool.exe -lp -json`: enforcement mode (it blocks drivers that don't meet its signing rules), evaluation mode (it records drivers it would block, and they still load), or not active. CiTool lists the policies only for an administrator, so from a prompt that isn't elevated `onl` prints a note in its place. On a Windows without `CiTool.exe` it says the mode is unknown.

### The API key

The service's API key is what a script or another PC sends to make changes over the API. Set it from an Administrator terminal with `onl api-key set`, which sends it to the service over the named pipe, once it has checked that the pipe is the service's and not another program's. The service keeps it in its own Windows Credential Manager store, which only the service's account (LocalSystem) can read.

```powershell
# Make a random key, save it, and print it this once.
./onl.exe api-key set --generate
# Or save one you already have, piped in. Typed at the prompt, it isn't shown.
'<your key>' | ./onl.exe api-key set
# Remove it.
./onl.exe api-key clear
```

The key is never taken on the command line, where any program on the PC can read it. It needs at least 16 characters, with no spaces. The API takes a new key, or stops taking a removed one, right away. Remote access is the exception: the service decides whether to listen beyond this PC when it starts, so after the first key it turns on at the next `Restart-Service OpenNetLimit`. After `api-key clear` it turns off at the next restart, and remote requests are refused until then.

Don't put the key in `OPENNETLIMIT_API_KEY` in the service's registry `Environment` value. Every local user can read that value, and the key makes changes over the API that the named pipe takes only from administrators. A service that still finds a key there uses it only when none is saved with `onl api-key set`, and writes a warning to its log and to the Windows Application event log each time it starts, until the variable is gone.

### The VirusTotal key

Looking a program up on VirusTotal takes an API key from your VirusTotal account. Save it from an Administrator terminal the way you save the API key:

```powershell
# Asks for the key without showing it.
./onl.exe virustotal-key set
# Or pipe it in.
'<your VirusTotal key>' | ./onl.exe virustotal-key set
# Remove it.
./onl.exe virustotal-key clear
```

The service keeps it in the same Windows Credential Manager store, which only the service's account can read, and uses a new key, or stops using a removed one, right away. Nothing sends the key back: the service's status and the app's Settings say only whether one is saved.

`OPENNETLIMIT_VIRUSTOTAL_API_KEY` in the service's environment still works when no key is saved, and it's the less safe way, since every account on the PC can read it there. The service says so in its log and in the Windows Application event log each time it starts, and `onl diagnose` says it too, until the variable is gone.

### Turning the API off

```powershell
./onl.exe api off
./onl.exe api on
```

The API runs on HTTP.sys, the web server built into Windows, inside a service that controls the PC's network. If no script of yours uses it, `onl api off` stops the listener at once and keeps it off after restarts. Unchecking **Local REST API, for scripts on this PC** in Settings does the same. The app and `onl` go on over the named pipe, `onl status` included, whether or not `OPENNETLIMIT_API_KEY` is set. `onl api on` starts the listener again without a restart. Both need an Administrator terminal. While `OPENNETLIMIT_API_DISABLED` is set the API stays off whatever you choose, and Settings says so.

### Removing your data

```powershell
./onl.exe data remove
```

This stops the service and deletes `%ProgramData%\OpenNetLimit`, with your rules, traffic history, settings and saved keys in it, and has the service remove the API key and VirusTotal key it saved. It doesn't ask first, and it needs an Administrator terminal. The uninstaller runs the same command when you check **Also remove my rules, history and saved keys**. If the folder is a link to another one, the command refuses and deletes nothing. A link inside the folder is removed, and what it points at stays.

It exits 0 when everything is gone and 1 when it refused or couldn't delete something, with the reason. Exit code 2 means the folder is gone but a saved API key or VirusTotal key may not be. Windows keeps those keys for the service's account, so only a running service can remove them. Start the service and run the command again.

The app's own settings for each Windows user, like its theme and language, are in `%LOCALAPPDATA%\OpenNetLimit` and stay.

### Without an API key

On the PC itself, a prompt run as administrator doesn't need `OPENNETLIMIT_API_KEY`. When the key isn't set and `OPENNETLIMIT_API_URL` points at this PC, a change the API turns away for want of a key goes over the named pipe the desktop app uses, which takes changes from administrators. Reads go the same way when the API is off or not answering. If the pipe turns a change down too, `onl` says on stderr whether you need an administrator prompt or the key. A few requests have no pipe route and still need the API: CSV output, `rules import --replace`, and stats over a span other than the default (`--days`, `--hours` or `--limit`).

The client reads these environment variables:

| Variable | Purpose |
|---|---|
| `OPENNETLIMIT_API_URL` | API base URL. The default is `http://127.0.0.1:47719`. |
| `OPENNETLIMIT_API_KEY` | Key used for mutations and every remote request. Optional for an administrator prompt on this PC. |
| `OPENNETLIMIT_API_TUNNEL=1` | The address on this PC is a tunnel to another PC's service, so send the key to the program that holds the port. |

`onl` sends the key to an address on this PC only when the service is what answers there. While the service is stopped, any program could listen on its port. The service reserves its addresses with Windows for itself and administrators each time it starts (`netsh http show urlacl` lists them), and `onl` checks the reservation and who holds the port after it connects. When another program holds it, `onl` sends nothing, names that program and exits 1. Your own scripts don't get that check, but the reservation keeps other programs off Windows' web server on that port for them too.

## Local API behavior

Local read endpoints do not require a key. Mutating requests require `OPENNETLIMIT_API_KEY`, sent through either `X-OpenNetLimit-Key` or `Authorization: Bearer <key>`.

The API answers only requests that name it. The `Host` header has to be `127.0.0.1`, `localhost` or `[::1]` with the port of an address it listens on (`127.0.0.1:47719` by default), or the host and port of an address set in `OPENNETLIMIT_API_URLS`. Anything else, a missing `Host` included, gets `421` with no body, before the key is looked at. So does a request whose `Origin` header names any other site, which is what a web page's requests carry. That keeps a web page whose name was pointed at 127.0.0.1 from reading the API. Through a `+` or `*` address, requests from another PC may name the PC any way they like, since every one of them needs the key.

Each caller gets a burst of 100 requests, then 50 a second. Every program on the PC counts as one caller (all of 127.0.0.0/8 and `::1`), and an IPv6 address counts by its /64. A request past that waits its turn instead of failing, so a script can add rules one at a time as fast as it likes. Only when 100 of its requests are already waiting does the next one get `429`. At most 16 of a caller's requests are handled at once, so one that sends its bodies slowly can't tie up the service. The others wait for one of those 16 to finish, in a line of their own that also holds 100. Wrong keys have a budget of their own, 10 tries that come back one every 6 seconds. A wrong key uses its try the moment it arrives, so sending guesses all at once gets no more of them through. Once the tries are gone, every request from another PC that carries a key gets `429` until one comes back, the right key included. On this PC only the wrong keys get `429`. The programs here count as one caller, so one that keeps sending a wrong key would otherwise lock out the rest. Their guesses still go no faster than 50 a second between them. Reads without a key still work meanwhile. Every `429` has a `Retry-After` header with the seconds to wait.

The service keeps track of up to 4,096 callers. Once that many are tracked and none of them has been quiet for 10 minutes, a new remote caller gets `429` with `Retry-After: 60`, while programs on this PC always get in. A request whose headers or body don't arrive within 30 seconds is cut off, and one that runs out of time inside the service gets `504`.

A service that couldn't load its rules (it isn't running as administrator) answers changes to `/api/v1/rules`, `/api/v1/alerts/rules`, `/api/v1/pc-limit`, `/api/v1/history`, `/api/v1/metered-networks` and `/api/v1/restore` with `503` and the reason in `error`. Reads still work, except `GET /api/v1/backup`, which gets the same `503` instead of a backup with the rules missing.

A change that's in force but couldn't be saved still gets `200` or `201`, with a `notSaved` object beside the usual fields. A restart loses that change. `file` is the file that couldn't be written, `reason` is why, and `message` says both in a sentence:

```json
{"ok":true,"id":"6a0c0d0e-...","notSaved":{"kind":"change","file":"C:\\ProgramData\\OpenNetLimit\\rules.json","reason":"Access to the path is denied.","message":"What you changed is in force but couldn't be saved to C:\\ProgramData\\OpenNetLimit\\rules.json, so a restart will lose it: Access to the path is denied."}}
```

Every change can answer that way: rules, alert rules, the whole-PC limit, Ask mode, auto-pause, metered networks and profiles. The field isn't there when the change was saved. Each save writes the whole file, so the next one that works keeps the earlier changes too. `GET /api/v1/status` has the newest problem that's still open as `problem`, in the same form, or `null`. Its `kind` is `change`, `quotaUse` (how much of the data caps is used couldn't be saved), `history` (traffic history couldn't be written) or `routedTraffic` (traffic the PC routes for others isn't counted toward the whole-PC limit, and `file` is `null`).

`PUT /api/v1/pc-limit` takes `{"downloadBytesPerSecond": 1048576, "uploadBytesPerSecond": 0, "includeLan": false}` and answers with the limit now in effect. Rates are bytes per second, and 0 leaves that direction uncapped. Add `"followLine": true` to have the limit follow the line, which pings 1.1.1.1 while it's on. The answer has that field only when it's on. Field names can be in any case. A negative rate, a field it doesn't know, a field given twice (in any mix of cases), a body with no rate in it (`{}` included) or one that isn't a limit at all gets `400` with the reason in `error`, and the limit already set stays.

`PATCH /api/v1/pc-limit` changes only the fields you send and keeps the rest as they are at that moment, so `{"uploadBytesPerSecond": 262144}` caps uploads without touching a download cap someone else just set. Any one field is enough. An empty body (`{}`), a field set to `null` or a negative rate gets `400`. `DELETE` is the same as a `PATCH` of both rates to 0: the limit goes off, and `includeLan` and `followLine` stay for the next time it's set.

`PUT /api/v1/profiles/{name}/pc-limit` takes the same body as `PUT /api/v1/pc-limit` and gives that profile a limit of its own, and `DELETE` on that path takes it away. Both answer with the profiles, each with its `pcLimit`, which is `null` when it goes by the usual one. A limit with 0 both ways is still the profile's own, so nothing is capped while it's active. `/api/v1/pc-limit` stays the limit for every profile without one, even while the active profile has its own.

`PUT /api/v1/history` takes `{"hourlyDays": 90, "dailyDays": 365}`. A field you leave out keeps its value, and a `dailyDays` of 0 keeps daily totals for good. `hourlyDays` outside 30 to 365, `dailyDays` from 1 to 89 or above 3650, a field it doesn't know, one given twice or set to `null`, or no field at all gets `400` and nothing changes. The answer is what `GET` gives, `hourlyDays`, `dailyDays`, `nextCleanupAt` (when older history is removed next, or `null` while no history is recorded) and `lastCleanupAt`, plus the setting before the change as `previous`.

A rule sent to `POST /api/v1/rules` or `PUT /api/v1/rules/{id}` names its target with `processName`, `processPath` or `serviceName`. A `serviceName` rule leaves the other two out. The same mistakes `rules add` turns away (a service beside a program, a networking service, a new rule on `svchost` by name) get `400` with the reason in `error`. An older rule on `svchost` by name, or on one of those networking services, can still be updated, so it can be turned off or renamed. A rule can't be changed to point at one, though. `PUT` only changes a rule that's there. One deleted since you read it gets `404` with `rule not found` and stays deleted, so send it to `POST /api/v1/rules` to add it back. `meteredOnly` (`true` or `false`) and `networkNames` (a list of names) make a rule follow the network like `--metered-only` and `--network` do, and they come back in `GET /api/v1/rules` and in an export. A blank name in `networkNames` gets `400`, in an import too. So does a filter that could never match: a `protocolFilter` other than `Tcp` or `Udp`, a `dnsDomainFilter` that isn't a domain name, a `countryFilter` entry that isn't two letters, or an empty string where a filter goes. Leave a filter out, or send `null`, for any traffic. `remotePortFilter` takes one port as a number (`443`), or a range or a list as text (`"27015-27050"`, `"80, 443, 8000-8100"`), and it comes back the same way: a number for one port, text for more. A range with its higher port first, a port outside 1 to 65535 and anything that isn't a port each get `400` with what's wrong. A rule saved before these checks can still be edited.

`GET /api/v1/rules` and `GET /api/v1/rules/{id}` add three fields to each rule. `matchedConnections` is how many connections the rule has decided, and `lastMatchedAt` is when the last of them came up, in UTC, or `null` when there hasn't been one. Each connection counts once, for the rule that won, so a rule behind another one on the same app stays at 0. Both are kept across restarts. `unnamedConnections` is for a rule with a domain: how many TCP connections its app opened to the internet since the service started without a name anyone could see, so the rule had nothing to match. Sending them back in a `PUT` changes nothing.

A data cap is the rule's `quota` object:

| Field | Meaning |
|---|---|
| `limitBytes` | How much the rule's traffic may use in one period, in bytes, both directions together. What one program on the PC sends to another isn't counted. The app's GB is 1,000,000,000 bytes, as phone plans bill, and its GiB 1,073,741,824. The command line has no option for a cap: send this object |
| `period` | `Daily`, `Weekly` (from Monday) or `Monthly` |
| `resetDay` | The day of the month a `Monthly` cap starts over on, from 1 to 31. In a shorter month, 29 to 31 mean its last day. It's 1 when you leave it out, and other periods ignore it. Anything outside 1 to 31 gets `400`. |
| `onExceeded` | `Block`, `WarnOnly`, or `Throttle` with a `throttleBytesPerSecond` above 0 |
| `warningPercent` | How much of the cap is used, in percent, when the warning comes. 80 when you leave it out |

A cap counts only while its rule applies. On a rule for 08:00 to 24:00, a download at 02:00 doesn't move it. If you change the rule's `trafficScope`, the cap keeps what it has counted and counts the new side from then on.

A cap keeps what it has counted when you change its `resetDay`. If the new day makes the current period start later, only the use since then stays, as far as the usage history can tell.

`GET /api/v1/quotas` says whether each cap will last at the pace so far. `willLast` is `true`, or `false` with the time it would run out in `runsOutAt`, in UTC. Both are `null` until the cap has counted for a fifth of its period, and again once it's used up. A cap added halfway through a period is judged by its use since then.

`activeFrom` and `activeUntil` are when a rule starts and ends. Send them with an offset (`2026-12-24T20:00:00-05:00`) or in UTC. A time without an offset counts as UTC, and they always come back in UTC. `schedule` is the hours it applies in, in the PC's own time: `{"startTime": "22:00:00", "endTime": "06:00:00", "activeDays": [5]}`, where days are numbers from 0 for Sunday, or names like `"Friday"`. Hours that run past midnight belong to the day they start on, so that one covers Friday night until 6 on Saturday morning. For more hours on the same days, add them beside the first as `"moreHours": [{"startTime": "12:00:00", "endTime": "13:00:00"}]`. Each needs both times, and a rule where one is missing gets `400`.

An alert rule needs a `thresholdBytesPerSecond` above 0. `processName` and `processPath` pick the program, and leaving both out watches every one. `direction` is `Download`, `Upload` or `Both`, and `cooldownSeconds` (300 unless you say) is how long it stays quiet after going off. `PUT` on an alert that isn't there gets `404`.

`PUT /api/v1/auto-pause` takes `{"enabled": true, "processes": ["VALORANT-Win64-Shipping"]}`. A field you leave out keeps its value, so sending only `processes` doesn't turn auto-pause back on. A name that can't be a program gets `400` and nothing changes. `POST /api/v1/profiles` and `PUT /api/v1/profiles/active` both take `{"name": "Gaming"}`. To let programs and networks switch the profile again, send `{"automatic": true}` to `PUT /api/v1/profiles/active`. `PUT /api/v1/profiles/{name}/triggers` takes `{"programs": ["steam"], "networks": ["Office"]}`, and a list you leave out stays as it is. Every profile request answers with `activeProfile`, the list of `profiles` with their `programs`, `networks` and `pcLimit`, `automatic`, and `choice`. Its `by` is `Hand`, `Program` (with `programName`), `Network` (with `networkName`) or `Nothing`, when no listed program or network is on. `GET /api/v1/status` has the same as `profileChoice`.

`PUT /api/v1/metered-networks` takes `{"names": ["My phone"]}`, the networks to count as metered whatever Windows says. What you send replaces the whole list, and an empty one clears it. Blank names are left out. A body without `names` gets `400` and nothing changes.

`GET /api/v1/backup` answers with the setup as one object: `version` (1 for now), `rules`, `alerts`, `profiles`, `pcLimit`, `autoPause`, `askMode` and `meteredNetworks`. When one of the files those come from didn't load when the service started, it answers `503` and names the file instead, since what stands in for it would look like your real setup. Fix the file and restart the service, or change that setting, which saves over the file. Send it to `POST /api/v1/restore` to put it in place, or to `POST /api/v1/restore?preview=true` to only check it. Both answer with `preview`, `before` and `after`, where the last two count `rules`, `alerts`, `profiles`, `autoPausePrograms` and `meteredNetworks` and say whether `pcLimit` and `askMode` are on. A section you leave out stays as it is. A newer `version`, a section it doesn't know or anything in one that can't be used gets `400` with what's wrong, and nothing changes. That includes an `autoPause` or `askMode` without `"enabled": true` or `false`, or with a field it doesn't know, since either would change protection without a word.

`GET /api/v1/status` has `serviceVersion`, the version the service runs, such as `1.4.1` (a service from before this field leaves it out). `onl status` notes on stderr when that isn't the version of `onl` itself, or the service is too old to send it, as after an update that couldn't restart the service, and `onl --version` prints the version of `onl` without asking the service. The status also has `pausedUntil`, when a timed pause ends in UTC, or `null` for a pause until resumed and while not paused. It has the network the service last read as `network`, with `metered`, `networkNames`, `inUseNames` (the connected networks the traffic goes out on: those with the default route, and only the ones with the internet when several have it) and, when a name on your list is what makes it metered, that name as `meteredByUser`. It's `null` before it could read one. `activeRules` counts only the rules in force on it. `driverBlockWarnedAt` is when Windows last logged that its driver policy [would block the WinDivert driver](enterprise-driver-deployment.md#windows-plans-to-block-the-driver), in UTC, or `null` when it hasn't. Limits keep working while Windows only logs it. `onl status` prints the same JSON, and adds a note about the driver on stderr. It also notes there when Killer's network tool, Dell SmartByte, Lenovo Vantage or cFosSpeed is running, since those can slow apps down too, and says where to turn it off. `onl diagnose` does the same. `historyProblem` says since when and why the traffic history isn't being saved, and which hours were lost if that went on for too long. It's `null` when nothing is wrong with it. `statsHourlyRetentionDays` and `statsRetentionDays` are the days hourly traffic and daily totals are kept, with 0 for daily totals kept for good. `limitOverruns` lists the last 20 times a limit didn't hold since the service started, newest first: an app more than 25% over its limit for 10 seconds. Each has `time`, `processName`, `ruleId`, `ruleName`, `direction`, `limitBytesPerSecond`, `measuredBytesPerSecond` and the network `adapter`. `followingLine` is `null` unless the whole-PC limit follows the line. Then it has `pingServer`, the server it pings, and the limit in force now as `downloadBytesPerSecond` and `uploadBytesPerSecond`. `PUT /api/v1/ask` takes `{"enabled": true}`, `{"askWhenMetered": true}` for turning it on by itself on metered connections, or both. It answers with the Ask mode status: `enabled`, `askWhenMetered`, `onForMetered` (it's on only because the connection is metered) and `pending`, the programs waiting with their `id`, `processName`, `processPath`, `processIds`, where they tried to go (`protocol`, `remoteAddress`, `remotePort`, `remoteHost`), `firstAttemptAt`, `lastAttemptAt` and `heldPackets`. `POST /api/v1/ask/answer` takes `{"id": "<prompt id>", "choice": "Block"}`, where `choice` is `Allow`, `AllowOnce`, `Block` or `Limit` (with `downloadBytesPerSecond` and/or `uploadBytesPerSecond`), and answers with the new status. A prompt that's no longer waiting gets `404`, and a Limit with no rate gets `400`.

`GET /api/v1/snapshot` has the speed of all apps together as `totalDownloadBytesPerSecond` and `totalUploadBytesPerSecond`, and the part of it that went over the internet as `internetDownloadBytesPerSecond` and `internetUploadBytesPerSecond`. The rest stayed on the local network or inside the PC. What goes through a VPN counts once in the four, so with one on they're less than the processes add up to: the app's row and the VPN's both have it. Each process has `totalBytesReceived` and `totalBytesSent` since the service first saw it, with the local network's part of them as `localBytesReceived` and `localBytesSent`.

In `GET /api/v1/snapshot`, each process carries `isBlocked` (a rule cuts it off), `trafficPriority`, `skipsPcLimit` (its rule leaves it out of the whole-PC limit), `hasOwnLimit` (it has its limit to itself, where the processes of an app usually share one) and `startedBy` (the program whose rule it follows because that one started it, or `null`). `downloadOverLimitBytesPerSecond` and `uploadOverLimitBytesPerSecond` are `null` unless its limit isn't holding, and then they're the speed of everything under that limit. Each svchost carries `services` (the short names Windows runs in it, or `null` before they're known), `isProtected`, and `networkingServices` (the ones that keep it from being limited).

```powershell
$headers = @{ 'X-OpenNetLimit-Key' = $env:OPENNETLIMIT_API_KEY }
Invoke-RestMethod http://127.0.0.1:47719/api/v1/status
Invoke-RestMethod http://127.0.0.1:47719/api/v1/rules -Headers $headers
```

## Service settings

| Variable | Purpose |
|---|---|
| `OPENNETLIMIT_API_URLS` | Semicolon or comma separated listener prefixes. |
| `OPENNETLIMIT_API_KEY` | Don't set it here. Every local user can read this value, so save the key with `onl api-key set` instead (see [The API key](#the-api-key)). A key saved that way wins over one here. |
| `OPENNETLIMIT_ENABLE_REMOTE_API=1` | Permits a non-loopback listener when a key is also set. |
| `OPENNETLIMIT_API_DISABLED=1` | Turns off the HTTP listener, whatever `onl api on` saved. To turn it off without editing the service, use `onl api off` (see [Turning the API off](#turning-the-api-off)). |
| `OPENNETLIMIT_VIRUSTOTAL_API_KEY` | Enables hash-only VirusTotal lookups. Files are not uploaded. Every account on the PC can read this value, so save the key with `onl virustotal-key set` instead (see [The VirusTotal key](#the-virustotal-key)). A key saved that way wins over one here. |
| `OPENNETLIMIT_VIRUSTOTAL_DISABLED=1` | Turns VirusTotal lookups off, even with a key saved. |
| `OPENNETLIMIT_VIRUSTOTAL_CACHE_HOURS` | VirusTotal cache duration. The default is 12 hours. |
| `OPENNETLIMIT_GEOIP_DB` | Path to a local MaxMind DB / DB-IP Country Lite (`.mmdb`) file for offline IPv4/IPv6 country filtering with zero outbound HTTP calls. Takes precedence over `OPENNETLIMIT_GEOIP_ENABLED`. Placing `dbip-country-lite.mmdb` in `%ProgramData%\OpenNetLimit\` enables offline lookup automatically. |
| `OPENNETLIMIT_GEOIP_ENABLED=1` | Enables online lookups for public remote IP addresses when no local MMDB database is configured. |
| `OPENNETLIMIT_GEOIP_ENDPOINT` | GeoIP provider base URL. |
| `OPENNETLIMIT_GEOIP_CACHE_HOURS` | GeoIP cache duration. The default is 24 hours. |
| `OPENNETLIMIT_PLUGINS_ENABLED=1` | Enables declarative webhook plugins. |
| `OPENNETLIMIT_PLUGIN_DIR` | Plugin manifest directory. The default is `%ProgramData%\OpenNetLimit\plugins`, which only administrators and the system can read. The service leaves the rights of a folder you pick here as they are, and warns in its log when other accounts can read it. |

Remote administration fails closed. OpenNetLimit ignores non-loopback listener prefixes unless both the remote flag and an API key are configured when the service starts.

### Reaching the API from another PC

A remote prefix on plain http (`http://+:47719/`, say) works, but the API key and every reply cross the network unencrypted, where anyone on the same network can read them. The service writes a warning saying so to its log and to the Windows Application event log each time it starts with one. Use one of these two setups instead.

**HTTPS with a certificate.** The service's listener uses whatever certificate Windows has bound to the port, so OpenNetLimit itself needs no certificate settings. In PowerShell run as administrator on the PC running the service:

```powershell
# A self-signed certificate is fine for trying it out. Use one from your own CA for anything lasting.
$cert = New-SelfSignedCertificate -DnsName 'my-pc' -CertStoreLocation 'Cert:\LocalMachine\My'
# The appid is any GUID. It only labels the binding.
netsh http add sslcert ipport=0.0.0.0:47720 certhash=$($cert.Thumbprint) appid="{$([guid]::NewGuid())}"
New-NetFirewallRule -DisplayName 'OpenNetLimit API' -Direction Inbound -Protocol TCP -LocalPort 47720 -Action Allow
# Read when the service starts. This replaces any variables the service already has here, so list those too.
# The key doesn't go here, where every local user could read it.
Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\OpenNetLimit' -Name Environment -Type MultiString `
    -Value 'OPENNETLIMIT_API_URLS=https://+:47720/', 'OPENNETLIMIT_ENABLE_REMOTE_API=1'
# Prints the new key once. Keep it for the other PC.
./onl.exe api-key set --generate
Restart-Service OpenNetLimit
Export-Certificate -Cert $cert -FilePath my-pc.cer
```

On the other PC, trust the certificate (a self-signed one only) and point `onl` at it:

```powershell
Import-Certificate -FilePath my-pc.cer -CertStoreLocation 'Cert:\CurrentUser\Root'
$env:OPENNETLIMIT_API_URL = 'https://my-pc:47720'
$env:OPENNETLIMIT_API_KEY = '<the key api-key set printed>'
./onl.exe status
```

**An SSH tunnel.** Leave the API on `127.0.0.1` and remote access off, turn on Windows' OpenSSH Server on the PC running the service, and forward the port from the other PC:

```powershell
ssh -N -L 47719:127.0.0.1:47719 you@my-pc
```

While that runs, `onl` on the other PC reaches the service at its default `http://127.0.0.1:47719`, and SSH encrypts the way there. Keep the same port on both ends: the service answers `421` to a `Host` with a port it doesn't listen on. Set `OPENNETLIMIT_API_TUNNEL=1` there along with the key, or `onl` sees that `ssh` holds the port instead of the service and keeps the key to itself. The service sees those requests coming from the PC itself, so reads need no key and changes still do. Anyone who can sign in to that PC over SSH can reach the API this way.

## Endpoints

| Endpoint | Access | Purpose |
|---|---|---|
| `GET /health` | Local read or keyed remote | Liveness check |
| `GET /api/v1/status` | Local read or keyed remote | Service diagnostics |
| `GET /api/v1/snapshot` | Local read or keyed remote | Current per-process traffic |
| `GET /api/v1/processes` | Local read or keyed remote | Tracked processes |
| `GET /api/v1/rules` | Local read or keyed remote | List rules |
| `GET /api/v1/rules/{id}` | Local read or keyed remote | Read one rule |
| `GET /api/v1/rules/explain?process=steam` | Local read or keyed remote | Which rule decides for a program, and why each other one does not apply. `isEnginePaused` is `true` while the engine is paused, when no rule is enforced |
| `POST /api/v1/rules` | Key required | Add a rule |
| `PUT /api/v1/rules/{id}` | Key required | Update a rule |
| `DELETE /api/v1/rules/{id}` | Key required | Remove a rule |
| `POST /api/v1/rules/import?replace=true` | Key required | Import rule JSON |
| `GET /api/v1/pc-limit` | Local read or keyed remote | Read the whole-PC limit |
| `GET /api/v1/pc-limit/suggestion` | Local read or keyed remote | The highest speeds in the traffic history, and 90% of them as a whole-PC limit |
| `PUT /api/v1/pc-limit` | Key required | Set the whole-PC limit |
| `PATCH /api/v1/pc-limit` | Key required | Change part of the whole-PC limit |
| `DELETE /api/v1/pc-limit` | Key required | Turn the whole-PC limit off |
| `POST /api/v1/engine/pause?stay=true` | Key required | Pause filtering and unload the driver. `stay=true` keeps it paused after a restart. `forMinutes=15` (1 to 1440) resumes by itself after that many minutes instead, and the status has the end as `pausedUntil`. A number outside that, or `forMinutes` with `stay=true`, gets `400` |
| `POST /api/v1/engine/resume` | Key required | Resume filtering |
| `GET /api/v1/stats/hourly` | Local read or keyed remote | Hourly history, `?format=csv` for CSV |
| `GET /api/v1/stats/daily` | Local read or keyed remote | Daily history, `?format=csv` for CSV |
| `GET /api/v1/stats/top` | Local read or keyed remote | Largest traffic users |
| `GET /api/v1/history` | Local read or keyed remote | How long history is kept |
| `PUT /api/v1/history` | Key required | Change how long history is kept |
| `GET /api/v1/groups` | Local read or keyed remote | List rule groups |
| `GET /api/v1/groups/{name}` | Local read or keyed remote | Read a rule group |
| `GET /api/v1/quotas` | Local read or keyed remote | Current quota states |
| `GET /api/v1/connections` | Local read or keyed remote | Recent connections |
| `GET /api/v1/connections/open?pid=1234` | Local read or keyed remote | Open connections, of one process or all |
| `POST /api/v1/connections/close` | Key required | Close one TCP connection, sent as `connections/open` lists it |
| `GET /api/v1/ask` | Local read or keyed remote | Ask mode, and the programs waiting for an answer |
| `PUT /api/v1/ask` | Key required | Turn Ask mode on or off, or have metered connections do it |
| `POST /api/v1/ask/answer` | Key required | Answer a waiting program |
| `GET /api/v1/auto-pause` | Local read or keyed remote | The games filtering pauses for |
| `PUT /api/v1/auto-pause` | Key required | Turn auto-pause on or off, or change its list |
| `GET /api/v1/metered-networks` | Local read or keyed remote | The networks you count as metered |
| `PUT /api/v1/metered-networks` | Key required | Change that list |
| `GET /api/v1/backup` | Local read or keyed remote | The whole setup in one object |
| `POST /api/v1/restore?preview=true` | Key required | Put a backup in place of the setup. With `preview`, only check it |
| `GET /api/v1/profiles` | Local read or keyed remote | List profiles and the active one |
| `POST /api/v1/profiles` | Key required | Add a profile |
| `PUT /api/v1/profiles/active` | Key required | Switch profiles, or go back to automatic |
| `PUT /api/v1/profiles/{name}/triggers` | Key required | Set the programs and networks that switch to a profile |
| `PUT /api/v1/profiles/{name}/pc-limit` | Key required | Give a profile its own whole-PC limit |
| `DELETE /api/v1/profiles/{name}/pc-limit` | Key required | Take a profile's own whole-PC limit away |
| `DELETE /api/v1/profiles/{name}` | Key required | Delete a profile |
| `GET /api/v1/alerts/events` | Local read or keyed remote | Recent alert events |
| `GET /api/v1/alerts/rules` | Local read or keyed remote | List alert rules |
| `GET /api/v1/alerts/rules/{id}` | Local read or keyed remote | Read one alert rule |
| `POST /api/v1/alerts/rules` | Key required | Add an alert rule |
| `PUT /api/v1/alerts/rules/{id}` | Key required | Update an alert rule |
| `DELETE /api/v1/alerts/rules/{id}` | Key required | Remove an alert rule |
| `GET /api/v1/verification` | Key required | Hash a local executable and query VirusTotal |
| `GET /api/v1/verification/cache` | Key required | VirusTotal answers still in the cache |
| `GET /api/v1/geoip` | Key required | Look up a public IP address |
| `GET /api/v1/geoip/cache` | Key required | GeoIP answers still in the cache |
| `GET /api/v1/plugins` | Local read or keyed remote | List loaded plugins, with only the scheme and host of each webhook |
| `POST /api/v1/plugins/reload` | Key required | Reload plugin manifests |

## Webhook plugins

Plugins are JSON manifests. They send selected events to an HTTPS endpoint and never load a DLL or script into the OpenNetLimit service.

```json
{
  "id": "alert-hook",
  "name": "Alert Hook",
  "version": "1.0.0",
  "enabled": true,
  "eventSubscriptions": ["alert.triggered", "quota.warning", "quota.exceeded"],
  "webhookUrl": "https://example.test/opennetlimit"
}
```

A webhook's address works like a password: anyone who has it can post to it. So the API and the named pipe show only its scheme and host, with `webhookPathHidden` set to `true` when there's more to it, and only administrators and the system can read the manifests in `%ProgramData%\OpenNetLimit\plugins`. Edit them in an editor you run as administrator.

A manifest with a plain `http://` address isn't loaded, since anyone on the way could read the address. The service says so in its log, with the manifest's path and the scheme and host, and the reason for any other manifest it turns down is there too. Hostnames that resolve to loopback, private, or link-local addresses are rejected, and the check runs on the address the connection actually goes to. Webhooks connect directly, never through a proxy, and don't follow redirects. Webhook requests have a ten-second timeout, and one that runs out doesn't hold up the rest.
