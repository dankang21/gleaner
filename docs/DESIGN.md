# Gleaner — design

Gleaner is a Windows desktop Usenet newsreader whose main purpose is **downloading binaries**. Its workflow is that
of a classic newsreader: subscribe to groups per server, download headers, browse a fast list where multi-part
binaries are collapsed into one line with a completeness indicator, select, and download. It adds what modern binary
downloaders do: multi-connection downloads, fill servers, NZB import/export, PAR2 verify/repair and archive
extraction. UI text is English.

Tech: C# (latest) / .NET 10 / WinForms, no third-party packages in `src/` (xUnit only in tests).

## Solution layout

```
Gleaner.sln
src/Gleaner.Core/            class library (no WinForms)
  Model/        shared data types (ServerConfig, AppSettings, PostItem, GroupState, ArticleRangeSet, download models)
  Common/       ILog/AppLog, SecretProtector (DPAPI), Fmt (formatting), FileNames (sanitizing)
  Nntp/         NntpClient, connection pool, overview parsing, exceptions
  Decoding/     Crc32, yEnc, UUencode, body auto-detection, RFC 2047 headers, MIME article parser
  Binaries/     SubjectParser, BinaryCollector (multipart → PostItem)
  Filtering/    QuickFilter (list filter box), FilterRuleEngine (persistent hide/highlight rules)
  Nzb/          NZB read/write, conversions
  Storage/      AppPaths, JSON stores, header cache, group list, queue persistence
  PostProcess/  PAR2 parse/verify/repair, archive extraction, external tools, PostProcessor pipeline
  Download/     DownloadManager (queue, workers, assembly, post-processing trigger)
  Services/     AppSession façade used by the UI (headers, groups, articles, downloads)
src/Gleaner.DemoServer/      in-process NNTP server (tests + "--demo" mode) and demo content
src/Gleaner/                 WinForms application
tests/Gleaner.Tests/<Module>/ xUnit tests, one folder per module, namespace Gleaner.Tests.<Module>
tests/Gleaner.UiTests/       UI autotest program: drives the WinForms app in demo mode through InternalsVisibleTo
```

## Conventions

- `Nullable` enabled, `ImplicitUsings` enabled, file-scoped namespaces, `sealed` classes by default.
- **Message-IDs are stored without angle brackets** everywhere (model, cache, NZB); `NntpClient` adds them.
- Async all the way for I/O; every async API takes a `CancellationToken`. No `.Result`/`.Wait()` on the UI thread.
- Core never touches WinForms. Events from core are raised on background threads; the UI marshals
  (`BeginInvoke`) and throttles refreshes with timers.
- Logging through `ILog` (`log.Info("Nntp", "...")`). Never log passwords (AUTHINFO PASS is masked).
- Names coming from the network (yEnc/UU names, subjects, NZB, PAR2) go through `FileNames.Sanitize` before
  touching the file system. Never let a name escape the target folder.
- Programs are started by full path (Explorer from the Windows folder, the tools by their configured or found path),
  never by a bare name the current folder could answer. A configured tool path counts only as a full path (Options
  refuses a relative one; one in settings.json is ignored and the tool found automatically, with a warning in the log
  at startup and whenever settings are applied, and the message of an archive that is not extracted because the tool is
  missing names the ignored path). Explorer runs in the Windows folder and gets the path in quotes (it splits its
  command line at commas). `Program.Main` first calls `SetDllDirectory("")`, so DLLs loaded later are not looked for in
  the current folder, and pickers leave the current folder as it was (file dialogs with `RestoreDirectory`, folder
  pickers through `UiUtil.ShowKeepingCurrentFolder`).
- Performance matters: groups can have millions of headers. Avoid per-header allocations beyond the strings that are
  kept; use spans, `ArrayPool`, `IBufferWriter<byte>`, `[GeneratedRegex]`.
- Comments only where the code is not self-explanatory. English UI strings.
- No external NuGet packages in `src/`. Everything needed is in the BCL.

## Threading model

- `NntpClient` is single-threaded; `NntpConnectionPool` hands each client to one user at a time.
  Interactive work (headers, group list, article view) acquires with `priority: true`, download workers with
  `priority: false`. Total connections per server never exceed `ServerConfig.Connections`.
- `GroupData` (in-memory headers of a group) is guarded by `GroupData.SyncRoot`; `PostItem.Segments` may only be
  enumerated under that lock. The UI works on `GetPostsSnapshot()` copies.
- `DownloadManager` owns its jobs under an internal lock; the UI reads `GetSnapshot()` on a timer.

## Data flow

1. **Group list**: `LIST ACTIVE` (+ `LIST NEWSGROUPS`) → `GroupListStore` → Group List dialog → subscribe
   (stored in `ServerConfig.SubscribedGroups`).
2. **Headers**: `AppSession.FetchHeadersAsync` → `GROUP` → gaps of `GroupState.Fetched` in the requested window
   → chunks of `HeaderChunkSize` fetched in parallel with `XOVER` (newest first) → each chunk: `HeaderCache.Append`,
   subjects RFC 2047-decoded, `BinaryCollector.Add` (parts with same poster + normalized subject become one
   `PostItem`), `GroupState.Fetched` updated → UI refreshes.
3. **Browse**: virtual `ListView` over the filtered/sorted snapshot. Quick filter + persistent rules
   (`FilterRuleEngine`). Columns: Subject, Parts (present/total), Size, From, Date, Age. Incomplete posts are
   colored, read posts are not bold, queued/downloaded posts are colored.
4. **Download**: selected posts → `AppSession.QueueDownload` (split into set jobs, PAR2 added) →
   `NzbMapper.FromPostsToDownloadFiles` → `DownloadManager.Enqueue`/`AddFiles` → workers
   (per server, per pool slot, by priority) → `BODY` → `BodyDecoder` (yEnc/UU) → write at offset
   (yEnc) or temp segments → finalize file (rename to sanitized yEnc name, CRC check) → job finished →
   `PostProcessor` (PAR2 verify → rename → repair (native) → extract (zip native, rar/7z via 7-Zip/UnRAR) →
   cleanup). Held-back PAR2 volumes are downloaded only if a repair needs them (or the PAR2 index could not be
   downloaded): a run that finds the job's PAR2 files gone (deleted after an earlier run verified the data, then
   Post-process Again) while none of its files is damaged or missing verifies nothing and fetches nothing ("PAR2 files
   gone, not verified again"; limitation: a data file moved or deleted since is not looked for, nor rebuilt); a file
   of the job that is Damaged without an output (finished before the app ended, then held by another program: not
   checked) still leaves the job with warnings. Limitation: the job's message is the summary of its latest run, so
   that message replaces the earlier one (such as "Repaired 4 blocks, extracted 2 archives"). The queue is saved
   before a post-processing run starts; cleanup deletes only the archives the run itself extracted.
5. **NZB**: import (menu, drag & drop, command line, watch folder) → job; export selected posts → .nzb. A watch-folder
   file is renamed `.imported` only once the queue holding its job is saved; until then it keeps its name and the save
   is tried again (`NzbWatchFolder`), and when the app closes it is renamed after the last save stored the queue. A file
   whose import fails is renamed `.failed` (logged); an NZB whose downloads are all in the queue already, some of them
   still waiting, is not queued again (logged, renamed like an imported one), while one whose downloads have all
   finished is imported again. An imported file that cannot be renamed (held open, no rename rights, every name taken)
   is remembered (`watch-imported.json`) and skipped while it is unchanged, in this session and at the next start; a
   changed file, or another one dropped under its name, is imported. A watch folder that is the download folder
   (compared by full path, case and a trailing separator ignored) is not watched (a warning is logged, and the Options
   dialog refuses it): downloads save single files straight into it, and an .nzb among them would be imported as a new
   job. A job saved into the watch folder by Download To is not guarded against. Only the watch folder skips an NZB
   whose downloads all wait in the queue: one imported by hand (menu, drag & drop, command line, a second instance)
   always makes a new job, so the same NZB opened twice while its job waits is downloaded twice (the second time into
   "name (2)"); remove the second job to stop it.

## Behaviour decisions

- **Charsets**: header and file-name bytes are decoded as strict UTF-8, then the configured `FallbackCharset`, and
  when that is empty the code page for non-Unicode programs (`GetACP`, set by the system locale: 949 on Korean
  Windows, also with an English regional format; the regional format's ANSI code page when that is UTF-8), then
  Windows-1252. `euc-kr`, `ks_c_5601-1987`, `ks_c_5601`, `cp949`, `uhc`, `windows-949` map to code
  page 949 (a superset). A `FallbackCharset` label that says nothing about 8-bit text (`us-ascii`, `unknown-8bit`, ...)
  also means the system code page, for headers as for names in PAR2 files and zip archives. NZB files follow the same
  rules (`Nzb/NzbCharset`): without a declared charset, or declared UTF-8 or us-ascii, each value is decoded on its
  own (UTF-8 when its bytes are valid UTF-8, else the fallback; character references keep the characters they stand
  for); a declared legacy charset decodes the whole file. After the fallback charset changed, the next header fetch
  of a group first reads its cached headers that were decoded with the old one again, extra copies of parts included
  (`AppSession.Recode`, see `cache\.recode\`); a header whose article the server no longer has at its number is
  dropped (a server line there without a message-id keeps the cached header's); an extra copy that makes a post anew
  (the post's own parts are gone from the server) keeps the post's read and delete marks.
- **Header volume**: header windows are bounded. `ProbeGroupAsync` (GROUP) runs before fetching; more than
  `HeaderPromptThreshold` (200,000) new articles → ask (Last N preselected) instead of fetching everything.
- **Renumbered groups**: when the server reports a high watermark below cached article numbers, or a low watermark
  above cached articles, the newest cached headers (up to 5 plain-ASCII message-ids) are compared with what the server
  has at those numbers before anything is dropped (a server line without a message-id there tells nothing and is
  not compared). Another article at a cached number means the group was renumbered
  (or the server entry now points at another provider): the cached headers, read and delete marks are dropped and the
  group is fetched afresh (logged); the marks go with the message-ids to the posts fetched again while the group stays
  open, once per post (a mark the user changed since does not come back with the post's parts fetched later). When the
  server has only articles below every cached number, its newest ones (one XOVER of at most 4,096) are
  searched for a cached article under another number; one found means renumbered, as above. Otherwise a backend
  lagging behind cannot be told from a lower numbering: the cache and its marks are kept, "New" and the probe find
  nothing new, and the lowest cached number is noted in the group state (logged once). The first fetch whose high
  watermark reaches it compares the cached articles from there on with the server's ones at the same numbers, also
  when the watermarks fit the cache by then, so the old numbers never hide the new numbering's articles; the check stays
  pending until the server shows at least one of those articles (its overview may lag behind its GROUP). Otherwise the
  cache is kept and articles below the low watermark are dropped as expired, by a fetch's own GROUP only: the low
  watermark a probe stored does not hide cached headers that are still recorded as fetched. Unless the server showed
  compared articles under their cached numbers (nothing to compare: the whole cache lies below the low watermark, as
  when the numbering moved up or the server entry now points at a provider with higher numbers; only 8-bit
  message-ids; or none of them shown), the marks of the posts dropped go with their message-ids to the posts fetched
  again while the group stays open, as for a renumbering. The group state also notes the host of the server entry its
  headers came from: when the user points the entry at another host (another provider, or another name of the same
  one; another port alone counts as the same provider), the next fetch or probe makes that comparison pending for every
  cached article, so it also runs while the watermarks fit the cache: the provider's own articles at the cached numbers
  keep the cache, other articles there mean it is fetched afresh with the marks following, as above. A state written
  before the host was noted is taken as it is.
- **Files on disk**: the queue only acts on files it can tell are a job's own. Outputs that a post-processing run
  moved without reporting it (it was stopped or failed, or the app ended during it) are looked for directly in the job
  folder, by creation time, length and sampled part CRCs (every file of the right length is compared), and followed
  only when exactly one file fits. A file finished right before the app ended, before the queue recorded it, is looked
  for under its name or a numbered unique name; it must be no older than the job and hold every downloaded part, else
  it is downloaded again (one the queue had recorded nothing of, downloaded whole between two saves, is looked for only
  when the job was downloading when the app ended, the file is not held back, and a file under its name is no older
  than the job: a job that waited for its turn wrote no file there, and the same post queued twice into one folder
  never takes the other job's file; a normal exit saves the queue in full and stores downloading jobs as queued, so
  only a crash leaves a job stored as downloading, except a job with such a file still looked for or compared before
  any of its parts is recorded: it stays stored as downloading, so the next start looks for the file again instead of
  downloading it a second time under another name). It is finished where it is and never changed: the parts the
  queue had not recorded (all of them when it had none) are downloaded only to be compared with it (no match: it is
  left alone and the file is saved again under another name; a part that cannot be downloaded any more, or only as a
  damaged copy, makes it Damaged, unless the declared CRC of the whole file vouches for it). Retry, or picking the
  file again, leaves it as it is while it is compared (logged): it is retried once it is finished. Limitation: the
  queue does not record how long such a part is in a joined file (parts without offsets, e.g. UU), so a joined file
  kept Damaged this way is not recognised as the job's afterwards: post-processing leaves it out (logged), Retry
  downloads the whole file again under another name, and Remove and Delete Files keeps it.
  Retry takes an output back only when it is the file the job saved (every downloaded part at its place, nothing else
  in it, no other file of the queue whose data is there records it: a file the user moved away no longer holds its
  name); else it leaves it alone and downloads the file again under another name (a retry the app ended during goes on
  from the data it had already taken back). Post-processing is given only the outputs that are still the job's files
  (no other job's file, the sampled parts match); the others are left out (logged). An output another job still
  records is given when it holds every part the job saved there and either that is all it holds (the file was saved
  whole) or none of the files that record it too has its data there (every part compared, also after a restart; for a
  file PAR2 made whole also the CRC of the whole file it verified, so the same release downloaded again after the
  first copy was moved away, damaged at the same place, is the new job's). Limitation: a record of a file that was
  never made whole, whose parts the new download holds exactly, keeps the file (it cannot be told apart): it is left
  out, and Retry downloads it again under another name. When
  every data file of a job is left out, none failed and only PAR2 files are left, the run is not started (the job's
  message says so): on their own they would take the files left out for damaged copies of theirs. A joined file
  (parts without offsets) whose part numbers skip a part the header list or NZB never had is saved Damaged ("n of m
  parts missing (not in the header list)"), so PAR2 rebuilds it; one whose parts fall short of its declared size (its
  last parts never listed) is Damaged too: the parts' =ybegin total= is not stored, so when the file is joined after a
  restart it says "N bytes missing (not covered by any downloaded part)" instead; limitation: UU parts say neither,
  so unlisted last parts go unnoticed. A file of a post set picked again once the header list has the parts such a
  Damaged file lacked (joined or not) is retried with them in its job: its output is taken back and those parts are
  downloaded into it; limitation: a lacking first part makes the pick another file of the job (files are keyed by their
  first part), saved next to the damaged one under a numbered name. Limitation: a single file (not of a post set, e.g.
  posted without file counters) has no job to join: picked again, it is a new job and is downloaded whole under a
  numbered name next to the damaged one, which is left as it is. Limitation: a UU part that comes in before the file's
  first part is stored cannot be decoded yet (it has no header line), so it is downloaded again once the first part is
  in (each part at most twice). Remove and Delete Files deletes an output only when no job in the queue records
  it and it is still the file the job saved there (sampled part CRCs; a file PAR2 made whole: the length and CRC PAR2
  verified, recorded as its size and CRC; a file being finished in place: the parts downloaded for it so far); a file
  nothing identifies is kept; a file kept is logged, also one that could not be deleted (open in another program,
  read-only). PAR2-rebuilt files under unknown names are matched to failed
  files by size, and not at all when two sizes are too close to tell apart. An archive extracted before is extracted
  again once a file of the job is finished, retried or moved by post-processing under its name.
- **PAR2 sets that name the same file**: every PAR2 set of a job is verified before any file is changed. When two sets
  name the same file (two downloads of the job under one name, each with its own PAR2 set), the file is the set's that
  vouches for it most (intact under its name, then an intact copy under another name, then a damaged copy with a good
  slice, then the job's damaged download without one that the set took for its file); the other set does not repair,
  replace, move or delete it, nor mark it damaged for the extraction, and looks for its own copy among the files that
  are its to change (its download saved as "name (1).ext" is repaired there). A file under the name of a set's file
  with none of the set's data in it (no matching slice, whatever its length) is not taken for that file's download: it
  is neither rebuilt nor replaced by a copy of that file nor waited for, unless the queue saved it there damaged
  (PostProcessRequest.DamagedFiles: parts joined without a missing one hold the data shifted): PAR2 rebuilds the file
  (from a damaged copy under another name when one has a good slice), and the rebuilt file takes its place (the PAR2
  dialog, which knows no job, does so with a file of the file's length there). Under a name that two of the job's sets
  give different files (two uploads of one name) the name does not tell whose download it is: only a set that took it
  for its file replaces it, any other rebuilt file of that name is put next to it; a damaged download there that both
  sets would take by its length alone (no good slice of either, the length of both files) is taken by neither and is
  left as it is. Limitation: a file rebuilt next to such a download is not recorded as the job's, so a later
  post-processing run rebuilds it again. A file of the job downloaded cleanly under such a name is left as it is: the
  job's message names it ("x does not match its PAR2 set (left as is)") instead of "PAR2 OK", and the PAR2 files are
  kept for a repair with the PAR2 dialog. A damaged download under a name no set knows (an obfuscated post,
  "name (1).ext") in which no set finds a good slice (a small file, one slice, an article missing) is taken for a set's
  file by its first 16 KiB, else by its length when that tells the file: the only missing file of that length in the
  job's sets, the only such download, a name that may be the file's (no extension, a generic one, or one of the set's),
  a set that came with ".par2" names. The set rebuilds the file and deletes the download; one taken by its length only
  when every byte of it that is not zero (the queue zero-fills the articles it could not get) is the rebuilt file's,
  else it is kept (logged). Limitation: two such downloads of one length, or two missing files of it, tell nothing:
  they are left as they are, the job's message says "N damaged files not identified by PAR2", and the PAR2 files are
  kept (no "PAR2 OK", not deleted after success). Limitation: the queue forgets an archive it extracted and deleted
  once a new download gets its name, so such a download saved damaged, without a PAR2 set of its own, is still taken
  for the old archive by the old set (its PAR2 files kept) and replaced by the old archive rebuilt from that set's
  volumes. A set is verified again only when a file it found, or one under the name of one of its files, changed since;
  a set short of recovery blocks is looked at again once the other sets are done (one of them may have repaired a file
  both name) before volumes are fetched or the job fails.
  Which set vouches for a path is a lookup (per set, rebuilt when its result changes), not a search of every set.
- **Private extraction folders**: an archive is extracted into a new `_gleaner-unpack-xxxxxxxx` folder next to it,
  which holds `.gleaner-lock` open (no sharing, deleted when closed) until the result is moved into place. The next
  extraction into the folder removes such folders that a crash left behind, but not one whose `.gleaner-lock` (or,
  without one, any file) is open: another Gleaner sharing the download folder is extracting there.
- **Native PAR2 only**: PAR2 verify and repair are native only; Gleaner never runs an external PAR2 program, because
  such a program picks the set, the packets and the file names by its own rules and could read or write files the
  native checks never saw.
- **Program folder**: nothing is downloaded into the folder Gleaner runs from (`AppContext.BaseDirectory`) or a
  folder above it (`Common/ProgramFolder`: full paths, case and a trailing separator ignored; a folder inside it is
  fine): a DLL saved or extracted next to Gleaner.exe would be loaded at the next start. The Options dialog and
  Download To refuse such a folder and name the program folder (`UiUtil.ProgramFolderRefusal`). The default download
  folder is `Downloads\Gleaner`, or `Downloads\Gleaner Downloads` when Gleaner runs from that folder or one inside it
  (Windows' Extract All proposes `Downloads\Gleaner` for a Gleaner.zip in Downloads). A job whose folder is one (a
  download folder saved before, Gleaner moved into the download folder) fails when it is queued, or when the stored
  queue is loaded, with its unfinished files ("The folder is or contains Gleaner's program folder; choose another
  download folder in Tools > Options, or another folder with Download To, and queue the files again"; the log line
  names the job's folder and the program folder): no download, finishing, restore or post-processing writes there,
  and nothing reopens the job (Retry passes it over, Post-process Again only logs the reason; posts picked again make
  a new job). A stored job that had finished keeps its status. Limitation: paths are compared as written, so another
  path to the same folder (an 8.3 short name, a junction or symbolic link, a SUBST drive, a share) is not recognised.
- **Queueing**: Space queues, Shift+Space queues at the top, Ctrl+Space queues everything visible. One job
  per post set (`DownloadJob.SourceKey` = group + poster + SetKey): later picks from the same set join that job and
  folder (`DownloadManager.AddFiles`). The set's PAR2 index and volumes are added automatically
  (`AutoAddPar2ForSets`); volumes are held back until a repair needs them. Single files are saved flat in the
  download folder (`SaveSingleFilesFlat`), plain data files only: PAR2 files and archives (a release posted without
  file counters) get a folder of their own, and the plain files picked together with a PAR2 file of their poster go
  there too, so the PAR2 files check and repair them. PAR2 files picked after their file was saved flat are saved
  apart from it and do not check it (move the file next to them and use Verify / Repair PAR2 Set). Such a job is named
  after its first PAR2 file or archive without its extensions, also that file's extension when it is named after a
  whole file name ("holiday.mkv.par2": "holiday"), so the job's folder is never the path of that file. A job given no
  folder is saved into the download folder plus its name (`SubfolderPerJob`); when another job in the queue already
  saves into that folder (a repost by another poster, the same NZB imported twice) it gets "name (2)", "name (3)", ...
  instead, so its files keep their real names (numbered copies break PAR2 renaming and multi-volume archives), unless
  every such job has finished and none of the files it saved is there any more (the user moved or deleted them: the
  release downloaded again goes where it went before). Only the queue counts: a folder holding files of a job cleared
  earlier is used again. Folders the user picked and the flat layout are shared, and so is the folder of a job of
  nothing but PAR2 files (picked after the files they check, or a fill another poster posted later): its set's files
  are there, and its PAR2 files take no data file's name. Its run only reads the other jobs' files there (a job never
  changes another job's file): a file it repairs is saved whole next to the damaged download ("name (1).ext", the
  job's message says "kept another name (name taken)") and extracted from there; limitation: a repaired volume of a
  multi-volume archive does not extract that way until it replaces the damaged volume. Limitation: PAR2 files picked
  later together with a plain file of their poster (say the release's .nfo) take that file into their job, which then
  gets a folder of its own like any other ("name (2)" while the release's job is in the queue) and checks nothing in
  the release's folder: pick them alone. The queue's folders are a lookup, so queueing thousands of jobs at once stays
  linear. Known limitation: a job whose folder would be the path of a file
  (an NZB "holiday.mkv.nzb" imported after "holiday.mkv" was saved flat) cannot make it, and the downloads pause with
  a write error until that file is moved or the job removed.
- **History**: `DownloadHistory` remembers downloaded files by first-segment message-id across sessions; opening a
  group marks such posts Downloaded (duplicate warning) and queued ones Queued.
- **Browsing binaries never downloads**: selecting a binary shows details built from memory; bodies are fetched
  only for an explicit preview (Enter) or a download.
- **Korean IME**: lists/tree/viewer disable the IME and resolve `Keys.ProcessKey` via `ImmGetVirtualKey`, so
  single-letter shortcuts work in Hangul mode.
- **TLS**: implicit TLS with the TLS versions Windows allows (`SslProtocols.None`: the system default, TLS 1.2 and
  1.3 on current Windows versions); certificate revocation is not checked (many providers' OCSP/CRL endpoints are
  slow or unreachable); invalid certificates only when the server allows it explicitly.
- **yEnc**: decoding follows the de-facto behaviour of common decoders (tolerant of `=` at line end, `..`
  dot-stuffing, missing trailers); CRC mismatches mark the segment, a fill server may replace it.

## Persistence (see Storage/AppPaths)

`%APPDATA%\Gleaner` (or `<exe>\data` when `portable.flag` exists) holds:

- `settings.json`: passwords DPAPI-protected. A password typed into the file by hand is encrypted when the file is
  loaded, and the file is saved at once.
- The download queue (format 2): `queue.json` lists the job ids in queue order, and each job is stored in
  `queue\<id>.json`. A save writes only the jobs that changed. Format 1, with every job in `queue.json`, still loads.
- `history.txt`: the download history.
- `watch-imported.json`: NZBs from the watch folder that were imported but could not be renamed (one entry per such
  file, forgotten once the file is gone or changed).
- `logs\gleaner.log`; past 5 MB it moves to `logs\gleaner.log.1` and a new log starts.
- `cache\<serverId>\`:
  - `groups.dat`;
  - `<group>.hdr`: compressed overview blocks;
  - `<group>.state.json`: fetched ranges, read marks, delete marks (one per part, like read marks), counts, the start
    of an interrupted New fetch, the fallback charset the cached headers were decoded with, where a pending
    numbering check starts and the host of the server entry the headers came from (see Renumbered groups).
- `cache\.rewrite\cache\<serverId>\<group>.hdr`: the copy a cache rewrite (expiry, compaction, headers read again)
  streams the kept headers into before it replaces `<group>.hdr` in one step; a leftover of an interrupted rewrite is
  deleted by the next one.
- `cache\.recode\cache\<serverId>\<group>.hdr`: headers read again after the fallback charset changed, kept until all
  are in (a cancelled or failed fetch goes on from there), then merged into the cache with one rewrite and deleted;
  also deleted when the group is closed, purged, loaded again or renumbered.
- Both scratch folders of a server are deleted with its cached headers when the server is removed.
- `gleaner.lock`: held while the program runs.
- `instance.key`: a random key used to name the single-instance pipe.

A file that exists but cannot be read (locked or an I/O error) is never replaced by defaults:
- settings and group states raise `StoreUnreadableException`;
- the queue stays unsaved until it can be read again;
- `watch-imported.json` is never saved over: watch-folder imports wait up to 10 s for it, then go ahead without it
  (logged).

## Build and test

```powershell
dotnet build Gleaner.sln -c Release
dotnet test tests/Gleaner.Tests/Gleaner.Tests.csproj
```

Release builds map the repository folder to `/_/` and the NuGet package folder to `/_1/` (`PathMap` in
`Directory.Build.props` and `Directory.Build.targets`) and leave out Source Link data, which would name the local folder
of a Git clone, so the binaries and PDBs hold no local paths; Debug builds keep the real paths for the debugger. Build
and publish put `LICENSE` (as `LICENSE.txt`) and `THIRD-PARTY-NOTICES.md` next to `Gleaner.exe`; a single-file publish
keeps them as separate files.

The tests that compare elapsed time with a fixed limit (`tests/Gleaner.Tests/TestTiming.cs`) carry the trait
`Category=Performance`. Their limits suit an ordinary PC. On a slow or busy machine, the environment variable
`GLEANER_TEST_TIME_FACTOR` (a positive number, 1 when not set) multiplies them, or a filter skips them:

```powershell
$env:GLEANER_TEST_TIME_FACTOR = "3"
dotnet test tests/Gleaner.Tests/Gleaner.Tests.csproj

dotnet test tests/Gleaner.Tests/Gleaner.Tests.csproj --filter "Category!=Performance"
```
