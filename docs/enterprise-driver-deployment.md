# Driver trust and enterprise deployment

OpenNetLimit uses WinDivert to inspect and control Windows network traffic. WinDivert includes a signed kernel driver named `WinDivert64.sys`. Loading that driver requires administrator rights.

## Why security software may alert

WinDivert is a legitimate open-source networking component, but malicious tools have also used it. Some EDR products therefore alert whenever the driver loads. An alert does not prove that OpenNetLimit is malicious, and it should not be ignored without validation either.

Before allowing the driver on a managed PC:

1. Download OpenNetLimit from the repository's GitHub release page.
2. Verify the release ZIP against its published SHA-256 checksum.
3. Confirm the bundled driver hashes below.
4. Test the release in the organization's normal staging environment.

## Bundled WinDivert 2.2.2 hashes

The files come from the `Native.WinDivert` NuGet package.

| File | SHA-256 |
|---|---|
| `WinDivert.dll` | `C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2` |
| `WinDivert64.sys` | `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` |

Verify a local copy with Windows PowerShell, from the folder where you installed OpenNetLimit or unpacked the ZIP:

```powershell
Get-FileHash ./WinDivert.dll -Algorithm SHA256
Get-FileHash ./WinDivert64.sys -Algorithm SHA256
```

Up to version 1.3.0 both files sat one level down, in `service`.

If the release contains different hashes, stop and compare the package version and release notes before creating an allow rule.

## Security tools that flag the driver

These tools flag what the driver can do: it reads, holds back and drops network traffic for whichever program loads it. That's the same in every app that uses WinDivert, so the name you see isn't a finding about OpenNetLimit. WinDivert is also on [LOLDrivers](https://www.loldrivers.io/drivers/45a31a17-f78d-48ec-beba-74f6bfc5f96e/), a public list of drivers that have been misused in attacks.

| Tool | Name it shows | File to allow | Where it keeps its allow list |
|---|---|---|---|
| Microsoft Defender | `Misleading:Win32/Malgent!AMTB` ([WinDivert #411](https://github.com/basil00/WinDivert/issues/411)) | `WinDivert64.sys`, SHA-256 `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` | Windows Security > **Virus & threat protection** > **Manage settings** > **Exclusions** > **Add or remove exclusions** > **File**. It takes a path, not a hash, and covers real-time scanning only ([Microsoft](https://support.microsoft.com/en-us/windows/add-an-exclusion-to-windows-security-811816c0-4dfd-af4a-47e4-c301afe13b26)). What it quarantined is under **Current threats** and in its Protection History. |
| Malwarebytes | `RiskWare.WinDivert.VulnDriver` ([Malwarebytes](https://www.malwarebytes.com/blog/detections/riskware-windivert-vulndriver)) | `WinDivert64.sys`, SHA-256 `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` | **Detection History** > **Allow list** > **Add item**, then pick the file ([Malwarebytes](https://help.malwarebytes.com/hc/en-us/articles/31589453538075-Add-or-remove-items-from-Malwarebytes-Allow-list)). Restoring it from quarantine with **Exclude this from future detections** checked does the same ([Malwarebytes](https://help.malwarebytes.com/hc/en-us/articles/31589479169179-Manage-quarantined-items-in-Windows-and-Mac)). |
| Bitdefender | Not confirmed. It stopped the driver for a user of another WinDivert app, and the report doesn't name the detection ([Throttle #18](https://github.com/FrancescoCoding/Throttle/issues/18)). | `WinDivert64.sys`, SHA-256 `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` | **Protection** > **Antivirus** > **Open** > **Settings** > **Manage Exceptions** > **Add an Exception**, by path, with **Antivirus** on ([Bitdefender](https://www.bitdefender.com/consumer/support/answer/13427/)). In Throttle #18 an exception didn't help and only removing Bitdefender did, so report the file to Bitdefender as a false positive too. |

"Not confirmed" means nobody has seen it for this page yet. Menu names change between versions, so if one doesn't match, look in the tool's own help.

If one of them stops the driver:

1. Restore `WinDivert64.sys` if the tool moved it to quarantine. It belongs in the folder where you installed OpenNetLimit, or in `C:\Program Files\OpenNetLimit Service` if you installed from the ZIP. Up to version 1.3.0, setup kept it one level down, in a folder called `service`, so an exclusion you made by path then needs the new one.
2. Compare its SHA-256 with the [published hash](#bundled-windivert-222-hashes). If it's different, don't allow it.
3. Allow that one file by its hash. If the tool only takes paths, allow the file's own path and no more than that.
4. Run `Restart-Service OpenNetLimit` in an Administrator PowerShell window.

## WDAC supplemental rule example

Use the organization's normal policy tooling to merge a supplemental rule. Do not replace an existing WDAC policy with this fragment.

```xml
<FileRules>
  <Allow ID="ID_ALLOW_WINDIVERT_DLL" FriendlyName="OpenNetLimit WinDivert.dll"
         Hash="64990197A2DB0373532FA44768C3DE4419116B7921033269C1C0536E433080C0" />
  <Allow ID="ID_ALLOW_WINDIVERT_SYS" FriendlyName="OpenNetLimit WinDivert64.sys"
         Hash="5ADED75D6BEB315849F698A78F8033DE26EB151955A1CBC01E3037320E2A0EB6" />
</FileRules>
```

These aren't the SHA-256 values from the table above. App Control matches the Authenticode image hash, which leaves the signature out of the calculation. To check them yourself:

```powershell
(Get-AppLockerFileInformation ./WinDivert64.sys).Hash
```

Hash rules are intentionally narrow. Recheck them whenever OpenNetLimit updates its WinDivert dependency.

## EDR deployment guidance

Create an allow rule for the verified file hash or the fixed installation path. Keep the exception limited to OpenNetLimit's service directory. Broad process or folder exclusions weaken the host and are not needed.

Useful external references:

- [WinDivert project documentation](https://reqrypt.org/windivert.html)
- [WinDivert source repository](https://github.com/basil00/WinDivert)
- [Sigma rule for WinDivert driver loads](https://detection.fyi/sigmahq/sigma/windows/driver_load/driver_load_win_windivert/)
- [LOLDrivers WinDivert entry](https://www.loldrivers.io/drivers/45a31a17-f78d-48ec-beba-74f6bfc5f96e/)

## Troubleshooting driver startup

Check `%ProgramData%\OpenNetLimit\last-error.txt` first, or run `onl diagnose` to collect a redacted diagnostics zip containing the Windows build, Memory Integrity state, antivirus products, `WinDivert64.sys` presence/signature status, and the Code Integrity events about it. Common causes include a service process without administrator rights, an EDR block, or a Windows code-integrity policy that rejects the driver.

### Windows Driver Policy (error 1275 or 577)

Since the April 2026 security update, Windows 11 can block kernel drivers that Microsoft didn't sign itself. It only records at first. It switches to blocking by itself once 30 days have passed and the PC has had 250 hours of use and 3 restarts without loading a driver the policy would block. Microsoft explains the steps in [The Windows Driver Policy](https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy).

`WinDivert64.sys` 2.2.2 carries two signatures: one from its publisher through Sectigo, and one from Microsoft Windows Hardware Compatibility Publisher. Both are timestamped, so they stay valid even though the certificates ran out in 2023. The driver has still been reported blocked with error 1275 on build 26300 ([WinDivert #414](https://github.com/basil00/WinDivert/issues/414)).

OpenNetLimit looks this up for you. When the driver is refused, the error in the app and in `onl status` names the policy that Windows blamed in the last two minutes: the Windows Driver Policy, Microsoft's vulnerable driver blocklist, Smart App Control, or your company's App Control policy by its name. Other programs ship a `WinDivert64.sys` too, so only events about the file Windows was loading for OpenNetLimit count. If an event doesn't say which file it was, the error says it isn't certain. If Windows logged nothing about the driver, the error says that too, and antivirus or Memory Integrity is the likelier cause. The lookup never takes more than two seconds. `onl diagnose` puts every such event still in the log in `driver-block-events.txt`, and says which ones are about OpenNetLimit's file.

To see for yourself, open Event Viewer and go to Applications and Services Logs > Microsoft > Windows > CodeIntegrity > Operational. Event 3077 that names `WinDivert64.sys` in OpenNetLimit's folder and policy `{8F9CB695-5D48-48D6-A329-7202B44607E3}` means it was the Windows Driver Policy. Policy `{D2BDA982-CCF6-4344-AC5B-0B44427B6816}` is the vulnerable driver blocklist. If there's no such event, look at Memory Integrity and your antivirus first.

<a id="windows-plans-to-block-the-driver"></a>

### Windows recorded that it would block the driver

While the Windows Driver Policy only records, the driver loads and your limits work. Windows writes event 3076 for each driver it would have blocked, and [Microsoft says](https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy#evaluation-criteria) it sets its count of use and restarts back to zero each time a PC loads one. So a PC that keeps running OpenNetLimit keeps putting the switch off. The PCs to watch are ones that already block, and ones where OpenNetLimit was off for the whole count and comes back after the switch.

OpenNetLimit looks for that event about its own `WinDivert64.sys` a few seconds after the engine starts, and once a day. When it finds one, the app shows a strip above the tabs, `onl status` adds a note, and `driverBlockWarnedAt` in the status has the time of the newest event.

What to do:

- Leave OpenNetLimit's service running. Windows starts its countdown over each time it sees the driver load.
- Install OpenNetLimit updates. If the driver has to change, the new one comes in one of them.
- Install Windows updates. Microsoft keeps a list of older drivers the policy still lets through, and that list changes with them.
- If Windows already refuses the driver, limits, blocks and data caps don't work. Your internet connection and your saved rules aren't touched. The policy can't let a single driver through, but an administrator can turn all of it off by following [Microsoft's steps](https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy#how-do-i-turn-off-the-windows-driver-policy). Microsoft warns that "Disabling this feature reduces the security of your device" and recommends keeping it on.

The warning stays until the service restarts and finds no such event from the last 30 days, so it can outlast the problem by a few weeks.

### Microsoft Defender quarantine (`Misleading:Win32/Malgent!AMTB`)

Microsoft Defender occasionally quarantines `WinDivert64.sys` or the upstream `WinDivert-2.2.2-A.zip` archive as `Misleading:Win32/Malgent!AMTB` ([WinDivert #411](https://github.com/basil00/WinDivert/issues/411)). If `onl diagnose` reports `WinDivert64.sys status: missing`, check Defender Protection History, verify the file SHA-256 against the table above, and allow only the verified hash or OpenNetLimit's service directory.

OpenNetLimit records service events in the Windows Application event log under the `OpenNetLimit` source. The log includes driver load failures and the path that was checked.
