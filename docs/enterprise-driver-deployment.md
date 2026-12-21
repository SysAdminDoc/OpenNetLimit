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

Verify a local copy with Windows PowerShell:

```powershell
Get-FileHash ./service/runtimes/win-x64/native/WinDivert.dll -Algorithm SHA256
Get-FileHash ./service/runtimes/win-x64/native/WinDivert64.sys -Algorithm SHA256
```

If the release contains different hashes, stop and compare the package version and release notes before creating an allow rule.

## WDAC supplemental rule example

Use the organization's normal policy tooling to merge a supplemental rule. Do not replace an existing WDAC policy with this fragment.

```xml
<FileRules>
  <Allow ID="ID_ALLOW_WINDIVERT_DLL" FriendlyName="OpenNetLimit WinDivert.dll"
         Hash="C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2" />
  <Allow ID="ID_ALLOW_WINDIVERT_SYS" FriendlyName="OpenNetLimit WinDivert64.sys"
         Hash="8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2" />
</FileRules>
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

Check `%ProgramData%\OpenNetLimit\last-error.txt` first, or run `onl diagnose` to collect a redacted diagnostics zip containing the Windows build, Memory Integrity state, antivirus products, and `WinDivert64.sys` presence/signature status. Common causes include a service process without administrator rights, an EDR block, or a Windows code-integrity policy that rejects the driver.

### Windows 11 Build 26300+ driver-signing policy (Error 1275 / Error 577)

Windows 11 Build 26300+ enforces an updated Windows Driver Policy (introduced April 2026) that rejects legacy cross-signed kernel drivers without Microsoft WHCP attestation signing, causing `WinDivert64.sys` (2.2.2) to fail with Windows error `1275` ("This driver has been blocked from loading") or `577` even when Memory Integrity (HVCI) is disabled. Track upstream WHCP-signed driver progress in [WinDivert #414](https://github.com/basil00/WinDivert/issues/414).

### Microsoft Defender quarantine (`Misleading:Win32/Malgent!AMTB`)

Microsoft Defender occasionally quarantines `WinDivert64.sys` or the upstream `WinDivert-2.2.2-A.zip` archive as `Misleading:Win32/Malgent!AMTB` ([WinDivert #411](https://github.com/basil00/WinDivert/issues/411)). If `onl diagnose` reports `WinDivert64.sys status: missing`, check Defender Protection History, verify the file SHA-256 against the table above, and allow only the verified hash or OpenNetLimit's service directory.

OpenNetLimit records service events in the Windows Application event log under the `OpenNetLimit` source. The log includes driver load failures and the path that was checked.
