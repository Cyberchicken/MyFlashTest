# MyFlashTest

Finds fake and faulty USB flash drives and memory cards (SD, microSD in a USB reader), and makes a fake one usable at its real size.

A fake drive declares, say, 64 GB but holds only 8 GB: what is written beyond the real capacity is silently lost. MyFlashTest finds the real capacity, tells you what to do and, if you want, formats the drive to the size that really works.

![The window](docs/window.png)

## What it does

- **Quick test** (about a minute): writes and reads back about a thousand points spread over the whole drive, then puts back what was there. It finds a typical fake at once and keeps your files.
- **Free space test**: fills the free space with test data and reads it all back, without cache, like h2testw. Your files are not touched.
- **Low-level test** (erases the drive): writes and reads every MB of the whole disk, finds where the real capacity ends, then formats the drive to that size.
- **Format to the real size**: one partition only as big as the part that holds data, so nothing written to it gets lost.

For every drive the window says what it knows (size, file system, the files on it, the last test) and offers one main button for the next step: test it, format it, or nothing to do.

### Parallel and resumable

- Several drives can be tested at the same time, each in its own process: the list shows how far each one is.
- Tests can be stopped and go on later from where they were, also after the PC was turned off, the drive was unplugged or got another letter. With *Resume half-done tests automatically* they restart by themselves when the drive comes back.
- Closing the window stops the running tests (it asks first); they can be resumed the next time.

![A test running](docs/running.png)

### Safety

- The quick test and the free space test never write over your files.
- Anything that erases the drive asks first, showing the files that would be lost, with *Cancel* as the default.
- Only USB disks are listed, and the disk Windows runs from is never touched.

### Results

- A catalog, one line per test (CSV, opens in Excel), and a detailed log, both next to the program, named after the computer: the folder can be shared by several computers through a cloud folder. If that folder is read-only, they go to %LOCALAPPDATA%\MyFlashTest. Running tests talk to the window through small status files in %LOCALAPPDATA%\MyFlashTest\status, deleted when the test ends.
- The serial number and the USB VID:PID of every drive are recorded, so a drive is recognised the next time.

## Download and run

1. Download `MyFlashTest.exe` from the [Releases](../../releases) page.
2. Put it in a folder of its own (the catalog and the log are written next to it) and run it. It asks for administrator rights: it needs them to read and write the disks directly.

Requirements: Windows 8 or later, with the .NET Framework 4.5 or later (already part of Windows 8.1, 10 and 11). Nothing to install.

### Try it without a drive

```
MyFlashTest.exe --demo
```

opens the window with made-up drives and fast made-up tests: nothing is written to any disk. Useful to see how it works before trusting it with a drive.

## Command line

```
MyFlashTest                      opens the window
MyFlashTest quick F:             quick test (about a minute), only free space is written
MyFlashTest full F:              full test of the free space; can be stopped and resumed
MyFlashTest lowlevel N --yes-erase [--format-after exFAT|FAT32|NTFS LABEL] [--restart]
                                 low-level test of disk N (ERASES it), then formats it at the real capacity
MyFlashTest format N MB|all exFAT|FAT32|NTFS LABEL --yes-erase
MyFlashTest --demo               the window with made-up drives
```

`MyFlashTest /?` lists all the options. Exit codes: 0 done, 1 error, 2 stopped (can be resumed), 3 already running.

### Following and controlling the tests

The window is only a view: every test runs as a process of its own. The command line can see and control the same tests, whether they were started here or from the window (which shows what happens, if it is open). This is also how a script or an AI agent can drive the program without the window.

```
MyFlashTest list [--json]        the drives and their state, as in the window
MyFlashTest report F [--json]    one drive: facts, files, state, the test running, its last lines
MyFlashTest start quick F:       any test above, in the background: returns at once
MyFlashTest stop F               stops the test on F (a test that no longer answers is ended)
MyFlashTest resume F             goes on with the half-done test of F
```

F is a drive letter (`F` or `F:`) or a disk number (`8`).

MyFlashTest is a window program, and a prompt does not wait for those: typed by hand, the answer shows up after the prompt. A script that wants to wait for the answer and read it reads its output, and then the program writes there and is waited for: `cmd /c MyFlashTest list --json`, or in PowerShell `MyFlashTest list --json | Out-String`.

## Limits

- A memory card in a USB reader shows the reader's serial number, not the card's. Many cheap drives and readers have no real serial number.
- The quick test checks points at fixed steps: it catches the usual fakes, which start over from the beginning past their real capacity. A drive that loses data only in a few places can escape it: the free space test or the low-level test are the thorough ones.

## Build

```
powershell -File build.ps1
```

builds `out\MyFlashTest.exe` with the C# compiler that is part of Windows (.NET Framework 4.8): nothing to install. `run.ps1` and `demo.ps1` open the built program.

## License

GPL v3: see [LICENSE](LICENSE).
