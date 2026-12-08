# Gleaner

Gleaner is a Windows newsreader for downloading binaries from Usenet. It is keyboard-first and uses the classic
three-pane layout: a group tree, a fast article list, and tabs for the article, the download queue and the log.

## Status

- Gleaner is an early version (0.1.0). So far it has been tested on Windows 11 against its built-in demo server and
  local test servers only, not against real Usenet providers, so expect rough edges.
- Most of the code was written by an AI coding assistant at the maintainer's direction.
- Use Gleaner only to download content you have the right to download.

## Features

- **Servers**
  - Several NNTP servers, each with its own priority. Priority 0 is the primary; higher numbers are fill or backup
    servers that fetch the articles the primary is missing.
  - A server that rejects the login is skipped and the next server takes over, until the login works again.
  - Implicit TLS, normally on port 563, and many connections per server.
  - Optional compression of the whole connection (COMPRESS DEFLATE, RFC 8054) when the server offers it.
- **Headers**
  - Downloaded in chunks over parallel connections into a per-group header cache, so a cached group opens at once.
  - "Get new", "get all" or "the newest N". A large first visit, or "get all" on a large group, asks before it
    starts.
- **Binaries**
  - yEnc (single and multi-part), UU and MIME attachments.
  - Post sets are recognised from "[1/6]" and "(1/10)" counters, and every post shows how complete it is.
  - Downloading any file of a set queues it into one job for that set and adds the set's PAR2 files.
- **Downloads**
  - Retries, then tries the next server when an article is missing.
  - Resumes after a restart without fetching the finished parts again.
  - Speed limit, automatic pause on low disk space, and CRC checks.
  - A file with missing parts or a CRC error is marked damaged unless PAR2 repairs it. A damaged data file makes its
    job end with a warning; a damaged PAR2 file does not, once PAR2 has verified the data.
- **Repair and extraction**
  - PAR2 verify and repair are built in. Recovery volumes are held back and fetched only when a repair needs them.
  - ZIP extraction is built in. RAR and 7z extraction use 7-Zip (`7z.exe`) or UnRAR when installed.
- **NZB**
  - Import from the menu, by drag and drop, from the command line or from a watch folder.
  - Export of any selection as an NZB file.
- **Filtering**
  - A quick filter supports words, `-exclude`, `"phrase"` and `/regex/`.
  - Persistent hide and highlight rules match on subject, poster, file name, size, completeness or age.
  - **Delete** hides posts for good, also after a restart. View > Show Deleted Posts lists them, and Article >
    Undelete brings them back.
- **Preview**
  - Images and text articles.
  - Charsets: UTF-8, EUC-KR/CP949, ISO-8859-x, quoted-printable and RFC 2047 headers. A configurable fallback charset
    covers raw 8-bit text.
- **Demo mode**: a built-in local server lets you try everything without a Usenet account.

## Requirements

- Windows 10 or 11 (x64).
- The [.NET 10 SDK](https://dotnet.microsoft.com/download) to build. A build you copy to another PC needs the .NET 10
  Desktop Runtime there.
- **Optional:** [7-Zip](https://www.7-zip.org/) (the full `7z.exe`) for RAR and 7z archives, or WinRAR's
  `UnRAR.exe` for RAR. Gleaner looks for them on the PATH, in the Program Files folders and, for 7-Zip, in the
  install folder recorded in the registry. You can also enter their full paths in Tools > Options.
- PAR2 verify and repair are built in; Gleaner never runs an external PAR2 program.

## Build and run

```powershell
dotnet build Gleaner.sln -c Release
```

```powershell
.\src\Gleaner\bin\Release\net10.0-windows\Gleaner.exe
```

To get a folder you can copy elsewhere:

```powershell
dotnet publish src\Gleaner\Gleaner.csproj -c Release -o publish
```

The published folder holds `LICENSE.txt` and `THIRD-PARTY-NOTICES.md` next to `Gleaner.exe`; keep them with it.

Give the program a folder of its own, such as `%LOCALAPPDATA%\Programs\Gleaner`, not a folder you download into.

Run the tests:

```powershell
dotnet test tests\Gleaner.Tests\Gleaner.Tests.csproj
```

The tests that compare elapsed time with a fixed limit carry the trait `Category=Performance`. On a slow or busy PC,
set `GLEANER_TEST_TIME_FACTOR` to a positive number (for example 3) to multiply their limits, or leave them out:

```powershell
$env:GLEANER_TEST_TIME_FACTOR = "3"
dotnet test tests\Gleaner.Tests\Gleaner.Tests.csproj
```

```powershell
dotnet test tests\Gleaner.Tests\Gleaner.Tests.csproj --filter "Category!=Performance"
```

## Try it without a Usenet account

```powershell
.\src\Gleaner\bin\Release\net10.0-windows\Gleaner.exe --demo
```

Demo mode starts a local NNTP server on 127.0.0.1 and subscribes to three generated groups:

| Group | Contents |
|---|---|
| `alt.binaries.gleaner.demo` | A zip with PAR2 files, four pictures, a damaged video, an 8 MB file of random data for speed tests, a UU-encoded file, a Korean file name, and a few text posts |
| `alt.binaries.gleaner.bulk` | 5,000 posts from 40 posters, for trying filters and large lists |
| `gleaner.test.text` | Text posts in plain ASCII, UTF-8 and EUC-KR Korean, quoted-printable, and a MIME attachment |

To try it:

1. Select `alt.binaries.gleaner.demo`. The headers are fetched automatically.
2. Select `Gleaner Demo Pack [1/6] - "gleaner-demo.zip"` and press **Space**.
3. Watch the job in the **Downloads** tab (Ctrl+2):
   - One article of the zip is missing on purpose, so Gleaner fetches one PAR2 recovery volume.
   - It then repairs the zip and extracts it.
   - The log tab (Ctrl+3) shows each step.
4. Select one of the `Sunset Photos` posts and press **Enter** to preview the picture.

The demo uses a throw-away data folder, `%TEMP%\Gleaner-Demo`, which is emptied every time demo mode starts.

## First steps with your own server

1. **Server > Servers... > Add**:
   - Enter the host, port (563 for SSL), user name and password.
   - Choose the number of connections and the priority (0 = primary).
   - **Test** checks the values.
2. **Server > Group List...** (Ctrl+G):
   - **Download List** fetches the server's groups.
   - Type part of a name to filter the list, then **Subscribe**.
3. **Select the group in the tree.** Gleaner fetches the new headers automatically. When more than 200,000 are
   waiting, it asks first: new ones, all, or the newest N (Tools > Options > Headers sets the limit). F5 also fetches
   new ones.
4. **Download:**
   - Filter the list (Ctrl+F) and select posts.
   - Press **Space** to download, or **Shift+Space** to put them at the top of the queue. Only binary posts are
     queued; text posts are not downloaded.
   - Downloads go to `%USERPROFILE%\Downloads\Gleaner` by default (`Downloads\Gleaner Downloads` when Gleaner is
     first started from `Downloads\Gleaner` or a folder inside it; Tools > Options changes it later). Post sets,
     archives, PAR2 files and imported NZB files get a `<job name>` folder there. A single plain file picked in the
     list is saved directly in the download folder, unless you pick it together with a PAR2 file of its poster: it
     then goes into the PAR2 files' folder, so they can check and repair it.
   - While another job in the queue still uses `<job name>` (for example when you download a repost of a release),
     the new job gets `<job name> (2)`, so its files keep their real names. A job of PAR2 files only (picked after
     the files they check, or a PAR2 fill posted later) saves into `<job name>` itself, so it can repair them.
5. **Tools > Options** sets the download folder, speed limit, PAR2 and extraction behaviour, header settings, the
   fallback charset, fonts and an NZB watch folder.
   - The download folder cannot be Gleaner's own folder or a folder above it, because a file downloaded or extracted
     there could be loaded as part of Gleaner. Tools > Options and Download To refuse such a folder. A job queued for
     one fails with a message: pick another folder and queue the files again.

## Keyboard

Gleaner is designed to be used from the keyboard. **F1** lists every shortcut; these are the main ones:

| Key | Action |
|---|---|
| Space / Shift+Space | Download the selection / download it first |
| Ctrl+Space | Download every visible post (asks first above 200 posts) |
| Enter | Preview the selected post |
| R / U | Mark read / unread |
| N | Next unread post |
| Delete | Delete (hide) the selection; Article > Undelete restores it |
| Ctrl+Shift+A | Extend the selection to the whole set(s) |
| Ctrl+F | Filter box (Esc clears it) |
| F5 / Ctrl+F5 / Shift+F5 | New headers / get headers... / refresh the counts of all groups |
| Esc | Cancel what is running: header download, group load, count refresh, article preview, group list download or connection test |
| F4 / Shift+F4 | Start / pause downloading |
| Ctrl+O / Ctrl+S | Import NZB / save the selection as NZB |
| Ctrl+G | Group list |
| F9 | Filter rules |
| F12 | Maximize the article list |
| Ctrl+1 / Ctrl+2 / Ctrl+3 | Article / Downloads / Log tab |
| F6 / Shift+F6 | Next / previous pane |

Single-letter shortcuts also work while the Korean IME is in Hangul mode.

## Data and settings

- **Data folder:** `%APPDATA%\Gleaner`. It holds:
  - `settings.json` and `history.txt`;
  - the download queue in `queue.json` and the `queue\` folder;
  - the header caches, read marks and delete marks in `cache\`;
  - the logs in `logs\`.
- **A data file that cannot be read** (for example while a backup or antivirus program holds it) is never replaced
  with defaults or an empty queue:
  - an unreadable `settings.json`, download queue or file of read and delete marks is reported and left unchanged;
  - an unreadable header cache is logged, and what could be read is shown;
  - an unreadable `history.txt` hides the "already downloaded" marks until Gleaner is started again;
  - an unreadable group list of a server is treated as not downloaded yet.
- **Portable mode:** create an empty file named `portable.flag` next to `Gleaner.exe`. Data then lives in a `data`
  folder next to the program.
- **Passwords** are encrypted with Windows DPAPI for the current Windows user; a password entered in Gleaner is never
  written in plain text. A password typed into `settings.json` by hand while Gleaner is closed is encrypted when
  Gleaner next starts, and the file is saved at once. If Windows cannot encrypt it, it stays as typed and the log
  says so.
- **Logs** (`logs\gleaner.log` and `logs\gleaner.log.1` in the data folder, and crash reports named
  `%TEMP%\Gleaner-crash-*.log`) contain your Windows user name in paths, server host names, your Usenet user name and
  the names of the posts you downloaded. Remove these before you attach a log to a public issue.
- **One instance per data folder:** starting Gleaner again hands its NZB files to the running window. A Gleaner that
  uses the same folder from another Windows session, another computer or through another path to it is refused.
- **Fallback charset** (Tools > Options > Headers): used for raw 8-bit headers and bodies that are not valid UTF-8.
  Empty means the Windows ANSI code page, for example 1252 on English Windows or 949 (EUC-KR/CP949) on Korean Windows.

## Command line

```text
Gleaner.exe [file.nzb ...] [--data <folder> | --demo]
```

| Argument | Meaning |
|---|---|
| `file.nzb ...` | Import NZB files (`.nzb` or `.nzb.gz`) into the queue |
| `--data <folder>` | Use this data folder instead of the default; cannot be combined with `--demo` |
| `--demo` | Demo mode (local demo server, throw-away data folder `%TEMP%\Gleaner-Demo`; while another Gleaner uses that folder, or the folder is a link or cannot be created, locked or emptied, a folder next to it: `Gleaner-Demo-<pid>`, `Gleaner-Demo-<pid>-<n>` or, as a last resort, `Gleaner-Demo-<32 hex digits>`) |

## Limitations

- Reading and downloading only; posting is not supported.
- TLS is implicit only (for example port 563); STARTTLS is not supported.
- RAR and 7z archives need an external 7-Zip or UnRAR. ZIP and PAR2 are built in.
- Tested at 96 DPI on a single monitor.

## For developers

| Path | Contents |
|---|---|
| `src/Gleaner.Core` | Everything except the UI: NNTP client, yEnc/UU/MIME decoding, set detection, filters, NZB, storage, PAR2 and extraction, the download engine, and the `AppSession` facade the UI uses |
| `src/Gleaner.DemoServer` | The in-process NNTP server and the generated demo groups |
| `src/Gleaner` | The WinForms application, built in code without designer files |
| `tests/Gleaner.Tests` | xUnit tests for every module of `Gleaner.Core` and for the demo content, plus end-to-end tests against the demo server |
| `tests/Gleaner.UiTests` | The UI autotest: a program that drives the WinForms application in demo mode |
| `docs/DESIGN.md`, `docs/UI.md` | Architecture, threading and behaviour decisions; the UI specification |

The source code and the UI autotest use no NuGet packages; `tests/Gleaner.Tests` uses xUnit.

The UI autotest starts Gleaner in demo mode and works through the main window and the dialogs in 50 steps. It saves
a screenshot of each step and of each dialog, and `autotest.log`, to the folder given on its command line, here
`autotest` (Git ignores it):

```powershell
dotnet run --project tests\Gleaner.UiTests -- autotest
```

It exits with code 0 when every step passed, 1 when a step failed or the tour could not run to its end, and 2 when it
did not finish within 6 minutes. `dotnet test` does not run it.

## License

Gleaner is released under the [MIT License](LICENSE). Parts of the CRC-32 code are adapted from zlib; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Security problems: see [SECURITY.md](SECURITY.md).
