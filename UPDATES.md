# Updating and restoring Rokat for Windows

**English** · [Русский](UPDATES.ru.md)

Open **Settings → About → Version and updates** to check for updates or
choose an update mode. Automatic mode downloads updates in the background
and installs them the next time you start Rokat. With **Notify only**, you
choose when to download and install. Manual mode checks for updates on request.

## Verify and install a ZIP manually

1. Download the Windows x64 ZIP and `rokat-release.json` from the same stable
   release on [GitHub Releases](https://github.com/rokat-project/rokat-client/releases/latest).
   Keep the original ZIP filename.
2. Obtain the publisher’s public key in PEM format and its SHA-256 fingerprint
   through an independent trusted channel.
3. In the folder containing a trusted copy of the [verification script](scripts/release/Verify-ClientRelease.ps1),
   run it with PowerShell 7.4 or later.

   ```powershell
   pwsh -File .\Verify-ClientRelease.ps1
   ```

   | Parameter | What to enter when prompted |
   | --- | --- |
   | `Archive` | Full path to the ZIP |
   | `Manifest` | Full path to `rokat-release.json` |
   | `PublicKey` | Full path to the PEM file |
   | `KeyId` | Lowercase SHA-256 fingerprint without separators |
   | `Version` | Expected release number without the `v` prefix |

4. **If verification fails, do not open the ZIP.** After a successful check,
   close all instances of Rokat and back up your profile.
5. Extract the entire ZIP into a new writable folder. Run the top-level
   `Rokat.exe`. If you used `--data-directory`, pass the same path.
   Keep the old folder until you confirm that your profile opens.

## Restore the previous version

After a successful in-app update, Rokat keeps the last working version.
Open **Settings → About → Version and updates**. Under the update mode,
select **Return to …** and confirm the restart. The button appears when a
local backup is available. End any calls, streams and file transfers, and
close other instances running from this folder. Rokat verifies the backup
offline and reopens the same profile.

If the client won't open, close all instances and run this command from
the top-level Rokat folder.

```powershell
.\Rokat.exe --restore-previous
```

If you used `--data-directory`, add it after `--restore-previous` with the
same path. If no local backup is available, install a verified ZIP in a new
folder using the steps above.
