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

### How the tests decide

The rules, found on real drives (cheap new ones, fakes, worn-out ones):

- **Low-level probe.** Before writing every MB, the low-level test writes 64 KB at up to 128 points at a regular step over the whole disk, then reads them back. It is there to catch a fake fast, not to find the exact boundary: that is the fill's job. Few points because on cheap drives each small scattered write costs 1-3 s (1024 points took up to 41 minutes). A regular step on purpose: fakes wrap around at round sizes, so a write beyond the capacity lands exactly on another point and shows up.
- **Where the fill stops.** On a fake that wraps around, at the wrap. Otherwise after the last good point (bad points below it are often damage done by the writes beyond the capacity: the fill sees). But a few good points far beyond a long bad stretch are not capacity (the last points written are often read back only because nothing wrote over them): when at least 3 points out of 4 after the first good stretch are bad, the fill stops at the end of that stretch. Otherwise, a bad area inside a good drive, the whole disk is checked.
- **Write everything, then read everything.** The low-level test and the free space test write the whole area first and read it back only after, never block by block. A fake that wraps around puts a write at 20 GB on top of what is at 6 GB: a block read back at once looks fine, the damage shows only when the 6 GB block is read after the later writes. And a block read back at once may come from the drive's own cache instead of its memory. While writing, the time left is for the whole test: the reading is reckoned at the writing speed, a cautious guess (reading is usually 2-3 times faster).
- **A drive that stops working.** 8 errors in a row and the test stops there; the next test of that drive writes only below that place.
- **A drive that does not answer.** A write that does not return holds the test inside Windows. After 2 minutes without progress the window shows NOT RESPONDING, and the test is marked not to resume by itself: should it end there, it waits for the user. After 10 minutes it no longer keeps the PC awake.
- **A drive that goes away** (unplugged, or dropped off the USB by itself, which faulty drives do): the test waits for it to come back and goes on, also as another disk number. Meanwhile it lets the PC sleep, and the window shows it as a gray row with Stop.
- **A write-protected drive** (worn-out drives lock themselves read-only): shown as WRITE-PROTECTED, and no test or format is started on it.
- **Keeping the PC awake.** A test keeps the PC from sleeping by itself only while it moves. Sleep or hibernation asked for by the user still happens; the tests survive it.

### How it is built

- **One exe** for the window and the command line. Windows makes a program either a window program or a console one; this is a window program that writes its answers to the console it was started from. The price: a script that wants to wait for the answer reads its output (see *Command line*).
- **Every test is a process of its own.** A drive that hangs inside Windows (a write that never returns) blocks only its own test: the other tests go on and the window keeps answering. Closing the window, or the window crashing, does not end the tests; the command line sees and controls the same tests as the window. Seen on real drives: four cheap drives under test together, one hung inside Windows for good halfway through its writes; the other three finished, and the window showed the fourth as NOT RESPONDING.
- **Tests are started through WMI**, so they are nobody's child: they go on when whatever started them is closed (a terminal, a script, an AI agent's shell, a program that ends all its children). Seen: two tests started from an AI agent's shell died when the app running the agent restarted, because they were its children.
- **Where the files are.** The catalog, the log and the half-done low-level tests are next to the program, named after the computer: the folder can be shared by several computers through a cloud folder. The half-done tests are `~*.tmp` files, which Dropbox does not sync (its rule for Office's temporary files). The live status of each test is a small file in `%LOCALAPPDATA%\MyFlashTest\status`, deleted when the test ends; not in `%TEMP%`, because a process started through WMI may get another `%TEMP%` than the window's.
- **Stop and one test per drive.** The window or the command line asks a test to stop through a named Windows event; a named mutex per drive keeps two tests from running on the same one. A test stuck inside Windows is not counted as running.
- **Keeping the PC awake** is done by a thread of its own, not by the test: a test stuck in a write cannot let go of anything, and its thread kept the PC awake until a restart.
- **A drive is recognised** by its serial number, USB VID:PID and declared size, never by its letter or disk number, which change every time it is plugged in.
- **Built with what Windows already has:** C# 5 and the .NET Framework 4.x compiler that is part of Windows. Nothing to install to build it or to run it.

### Results

- A catalog, one line per test (CSV, opens in Excel), and a detailed log, next to the program (see *Where the files are* above). If the program's folder is read-only, they go to `%LOCALAPPDATA%\MyFlashTest`.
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
MyFlashTest wait --hours 12      returns when no test is running (exit 1 if one still is after 12 hours)
```

F is a drive letter (`F` or `F:`) or a disk number (`8`).

MyFlashTest is a window program, and a prompt does not wait for those: typed by hand, the answer shows up after the prompt. A script that wants to wait for the answer and read it reads its output, and then the program writes there and is waited for: `cmd /c MyFlashTest list --json`, or in PowerShell `MyFlashTest list --json | Out-String`.

## Limits

- A memory card in a USB reader shows the reader's serial number, not the card's. Many cheap drives and readers have no real serial number. Without one, Windows tells a drive by the USB port it is in: plugged into another port, it is a new drive to the program, its half-done low-level test is not found, and its low-level result is not tied to it (it stays in the catalog and the log).
- The quick test checks points at fixed steps: it catches the usual fakes, which start over from the beginning past their real capacity. A drive that loses data only in a few places can escape it: the free space test or the low-level test are the thorough ones.

## Build

```
powershell -File build.ps1
```

builds `out\MyFlashTest.exe` with the C# compiler that is part of Windows (.NET Framework 4.8): nothing to install. `run.ps1` and `demo.ps1` open the built program.

## Contributing

The code was written by Claude, Anthropic's AI, not by me: I decided what it should do and tested it on real drives, but I can't write C#. So I can't maintain it much: pull requests are welcome, and so are forks.

## License

GPL v3: see [LICENSE](LICENSE).
