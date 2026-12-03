# Windows Voice Access for Wispr Flow

Say **“begin dictation”** to start a hands-free Wispr Flow recording. Say **“end dictation”** to stop recording, paste the transcript and restore the Voice Access mode you started in. If you began in default mode, ordinary speech can enter text again. If you began in command mode, Voice Access keeps listening for commands.

## Set up on another PC

1. On x64 Windows 11, open **Settings → Accessibility → Speech → Voice access**. Finish microphone and language setup, select **English (United States)** and confirm that **“open voice shortcuts”** opens the shortcuts page. This release configures the `en-US` profile. The spoken workflow was tested on Windows 11 25H2, build 26200. [Microsoft’s voice shortcut guide](https://support.microsoft.com/en-us/accessibility/windows/voice-access/use-voice-to-create-voice-access-shortcuts)
2. Install Wispr Flow, sign in and allow microphone access. In Flow’s keyboard shortcut settings, set **hands-free** to **Ctrl + Windows + Space**. In a scratch text field, check that one press starts recording and a second press stops it and pastes text. [Wispr Flow hands-free setup](https://docs.wisprflow.ai/articles/6391241694-use-flow-hands-free)
3. In a normal PowerShell window, run the commands below. The installer builds the mode-memory and shortcut-recovery helpers with the Windows .NET Framework compiler, verifies both executables and starts them for your account. If you already use v0.1.0, running the current installer adds recovery to your existing shortcuts.

```powershell
git clone https://github.com/brycelelbach/windows-voice-access-wispr-flow.git
cd windows-voice-access-wispr-flow
.\install.ps1
```

   To install without Git, download the current source ZIP, extract it, open PowerShell in the folder containing `install.ps1` and run `.\install.ps1`. [Download the current source](https://github.com/brycelelbach/windows-voice-access-wispr-flow/archive/refs/heads/main.zip)

4. When the installer reports `ConfigChanged = True`, restart Voice Access to load the two phrases. Use the Voice Access Settings menu to turn it off, then launch **Voice access** from Start or Accessibility settings. If the toolbar says **Sleep mode**, say **“Voice access wake up.”**
5. In a scratch text field, say **“switch to default mode,”** then **“begin dictation.”** Wait for Flow’s recording cue, dictate a sentence and say **“end dictation.”** Check that the sentence appears and the Command mode label clears. Repeat after saying **“switch to command mode.”** This time the Command mode label should remain. Windows can briefly display **“Cannot open …Return to default.lnk”** on this branch. Your next voice command works immediately.

## Optional stop-phrase cleanup

Flow can hear the words used to stop it before the recording ends. The original setup used four personal snippets with empty expansions, namely `end dictation`, `end dictation.`, `and dictation` and `and dictation.`. The last two cover a common mishearing. Flow removes matching phrases anywhere in a transcript, including intentional mentions. Adjacent punctuation or whitespace can remain. [Wispr Flow snippet behavior](https://docs.wisprflow.ai/articles/5784437944-create-and-use-snippets)

To reproduce those rules on a Windows desktop version whose snippet editor rejects empty expansions, quit Flow, run the following from the source checkout or extracted ZIP with Python 3, then reopen Flow. The script uses one SQLite transaction, preserves unrelated entries and stops on a conflicting active personal rule. You can remove these entries later under **Flow → Snippets → Personal**.

```powershell
py -3 scripts/stop-phrase-snippets.py
```

## How the two shortcuts work

| Phrase | Actions in order |
| --- | --- |
| **begin dictation** | Signal the helper with Ctrl + Alt + Shift + F9 to remember the starting mode. Switch Voice Access to command mode. Send Flow’s Ctrl + Windows + Space toggle. |
| **end dictation** | Send the Flow toggle. Select command mode as the fallback. Signal the helper with Ctrl + Alt + Shift + F10. Open the temporary shortcut. If it opens successfully, execute the native default-mode action. |

The helper reads a narrow strip at the right edge of the Voice Access toolbar when it receives the first signal. It recognizes default mode from a blank mode label next to visible toolbar controls. The second signal creates a five-second `Return to default.lnk` only when the stored default reading belongs to the same Voice Access window and process. A missing link ends the native action sequence and leaves command mode active. A covered toolbar, an unreadable indicator or a restarted Voice Access process also selects this fallback.

The helper keeps the reading in memory. It registers two global hotkeys and takes a toolbar sample on demand. Flow handles microphone capture and transcription. The spoken phrases require Voice Access to be awake in default or command mode. After manually stopping or canceling Flow, check the recording indicator before saying either phrase, since both send the same toggle.

## When Voice Access hears the phrase but rejects the command

If Voice Access heard the right phrase and Flow stayed in its previous recording state, **say “hide numbers,” pause, then say “begin dictation” or “end dictation” by itself**. “Hide numbers” is a built-in Voice Access command. On Windows build 26300.9974, recognizing a built-in command clears a state that can block both shortcuts after Voice Access shows command suggestions. The helper displays this instruction when it detects that Windows matched a shortcut and skipped its first action. [Microsoft’s voice command list](https://support.microsoft.com/en-us/accessibility/windows/voice-access/voice-access-command-list)

This can happen mid-recording because Voice Access stays in command mode to hear the stop phrase. It may interpret ordinary prose as a command and show suggestions when it cannot fill in the command’s arguments. On the affected build, Windows can then identify a custom shortcut, display “Pressing,” and return to the old suggestions before it sends the first keypress. A built-in command clears that state so the original shortcut can run its full sequence, including mode restoration.

If you hear the helper’s **Windows chime**, repeat the shortcut once. The chime confirms that Windows reloaded its command recognizer on the selected microphone. For a shortcut lookup failure, `VoiceShortcutRecovery.exe` checks that the shortcut is enabled, verifies that two spellings of the microphone ID resolve to the same active device, and switches between them. It restores the original ID and waits for Windows to confirm the reload. Both forms of detection depend on Voice Access diagnostic messages that can change between Windows builds.

The helper writes connection and recovery status to `%LOCALAPPDATA%\Voice Access Shortcut Recovery\recovery.log`. The same directory contains `shortcut-trace.log` and, after rotation, `shortcut-trace.previous.log`. Together they retain up to 4 MiB across Voice Access and helper restarts. The trace stores UTC timestamps, the Voice Access process ID and predefined event categories. Audio, dictated text, arbitrary keys and file paths are excluded.

For a missed shortcut, locate the attempt by time. The trace distinguishes a standalone phrase from one joined to other speech. Follow the intent lookup, command controller, keyboard dispatch and final feedback in order. A keypress preview can appear before any key is sent. Compare a failed attempt with an adjacent working shortcut. A first-frame record and minute-by-minute frame counts show whether Windows was supplying diagnostics. The log also marks a busy diagnostic channel or records lost to queue overflow. A gap limits what can be concluded about that interval.

For a shortcut that reached the Flow hotkey, compare the UTC event time with the session start and audio duration in Flow’s local History. Those fields can corroborate a recording and its approximate end. They cannot identify which input stopped it.

To update an existing installation, rerun `.\install.ps1` from the current source. The installer updates the recovery helper in place. If it reports `ConfigChanged = False`, your existing shortcuts are already loaded and you can keep using the running Voice Access session.

## Installation and removal

The installer merges two shortcuts into `%APPDATA%\VoiceAccess\CustomCommands\en-US\CustomCommands.json`. It creates this file on a fresh profile and preserves unrelated commands. It writes a timestamped backup alongside each existing file it changes and prints the backup path. A conflicting phrase or intent stops installation so you can resolve it in Voice Access. A matching installation can be rerun without duplicating commands or replacing their IDs.

The mode-memory executable, license and default-mode shortcut template live in `%APPDATA%\VoiceAccess\WisprModeMemory`. The recovery executable lives in `%LOCALAPPDATA%\Programs\Voice Access Shortcut Recovery`. **Wispr Voice Access Mode Memory.lnk** and **Voice Access Shortcut Recovery.lnk** launch the helpers at sign-in. If the mode-memory helper exits immediately, check for another copy or an app using Ctrl + Alt + Shift + F9 or F10. If a Windows update changes toolbar geometry or the native shortcut format, repeat the two spoken checks above.

To remove both helpers, their login items and the matching voice shortcuts, run the following from the checkout or extracted ZIP, then restart Voice Access. Flow snippets are managed separately in Flow.

```powershell
.\install.ps1 -Uninstall
```

## Reproduce the executables and test setup

```powershell
.\build.ps1
.\build.ps1 -Recovery
.\tests\install-test.ps1
.\tests\recovery-test.ps1
py -3 tests/snippets-test.py
```

The mode-memory executable retains its v0.1.0 product version. The build uses the Windows Framework64 C# compiler, restores each executable’s recorded PE timestamp and module ID, then checks its SHA-256. Use `-Development` for modified sources. Run `.\package.ps1` to create a ZIP with both verified executables and the installer. [Build hashes and metadata](release.json)

The installer tests use a temporary profile. On a Windows test machine with the two hotkeys available, `.\tests\install-test.ps1 -ExerciseProcess` also starts the listener and verifies that reinstall keeps a single instance. GitHub Actions runs this check on Windows. Use the spoken checks under setup to verify the microphone, Flow and toolbar on the target PC.

For a live recovery check on a test PC, use `.\install.ps1 -NoStart` on a fresh installation, load the shortcuts in Voice Access and leave it listening. The following command simulates one rejected “begin dictation,” exercises the real recognizer reload and returns exit code 0 when Windows confirms recovery. Run `.\install.ps1` afterward to start the helpers normally.

```powershell
$recovery = Join-Path $env:LOCALAPPDATA 'Programs\Voice Access Shortcut Recovery\VoiceShortcutRecovery.exe'
(Start-Process -FilePath $recovery -ArgumentList '--verify-once' -Wait -PassThru).ExitCode
```

## License

Apache License 2.0 with LLVM Exceptions. SPDX identifier `Apache-2.0 WITH LLVM-exception`. [Full license](LICENSE)
