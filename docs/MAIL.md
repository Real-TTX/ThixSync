# Mailboxes in ThixSync, and restoring backups – concept

> Status: **approved on 2026-12-10 with the recommendations of section 11, built the same day on the branch `feature/mail`**
> (steps 1–6 of section 12; tested against an IMAP server in the test process, not yet against real providers). Where the build
> differs from the text below, section 13 says so. The owner's question (2026-12-09): "Can ThixSync also do mailboxes? Sync, then
> restore? For migrations, e.g. sync mailbox 1 with mailbox 2?"

## The idea in one paragraph

A mailbox becomes **one more kind of storage**. An IMAP account looks to the engine like a folder tree: an IMAP folder is a folder,
every message is an `.eml` file with a **name that is the same on every server**, because it is computed from the message itself.
Then the jobs that exist already do the rest, with no engine of their own for mail. **Backup** IMAP → NAS keeps a readable copy of
every message. **Restore** is the same pair the other way round. **Migration** is IMAP → IMAP as a Backup job that is run again
until the MX records point to the new server. Two small things are added to the engine for it: messages never change (so a name
decides), and messages have **flags** (read, starred, answered …), which travel next to the bytes and not in them. A general
**Restore page** comes too, for every backup job and not only for mail.

## What there is today (checked 2026-12-10)

| What | Today |
|---|---|
| ThixSync | 27 connection types, all of them file storages behind `IStorage` (list, get, read, write atomically, folders, delete, move). No mail, no calendars, no contacts. |
| Backup in ThixSync | Mode *Backup* never deletes on the target; overwritten and deleted files go to `.thixsync/versions/<yyyyMMdd-HHmmss>/<path>` on the side they came from, pruned by age and count. |
| Restore in ThixSync | **None.** `ItemOperations.RestoreAsync` only puts a version back when a copy fails halfway. A user restores by making a reverse job or by copying out of `.thixsync/versions` by hand. |
| MatMail | A **server** (Docker, PostgreSQL). Connected provider accounts have a role: *Mail*, *Backup* (copies everything, never deletes at the provider), *Migration* (moves a whole account into a MatMail mailbox), *Send only*. `MailSync/ImapAccountSync.cs`: MailKit, new messages by UID above a stored position per folder and UIDVALIDITY, flags compared both ways (`FlagSync.cs`), Message-ID normalised. |
| Matarchive | An older server project with IMAP/POP3 → SMB archive tasks. Not developed further. |

So the server side has mail migration, but only **into MatMail**. What is missing is the desktop tool: any mailbox to any mailbox,
any mailbox to a folder, and back again, with no server to install. That is ThixSync's place.

## 1. Mailbox connections

A new group **E-Mail** in the type picker (`ConnectionGroup.Mail = 4`), after ThixApps:

| Type | `ConnectionKind` | Sign-in | Remarks |
|---|---|---|---|
| **IMAP** | `Imap = 90` | address + password / app password | Server, port and TLS found from the address (section 1.1); any provider: Strato, IONOS, Netcup, all-inkl, web.de, GMX, T-Online, iCloud (app password), Dovecot, MatMail's own IMAP. |
| **Gmail / Google Workspace** | `Gmail = 91` | app password first, OAuth later (section 11, question 4) | IMAP with the Gmail extensions (`X-GM-LABELS`, `X-GM-MSGID`): labels instead of folders (section 5). |
| **Microsoft 365 / Outlook.com** | `Microsoft365Mail = 92` | OAuth in the browser (XOAUTH2), the Microsoft app registration that exists | IMAP with `https://outlook.office.com/IMAP.AccessAsUser.All`. Basic auth is switched off at Microsoft, so there is no password variant. |

Every type can be source **and** target, like every other type. The fields come from `ConnectionCatalog` as for all types; the
password goes to the `TokenStore` and is never synced to MatCloud.

Not in this concept: **POP3** (no folders, no flags, only an inbox: at most a source, and MatMail covers it), **Exchange on-premises
via EWS**, **Outlook PST files** (section 10).

### 1.1 Finding the server from the address

The user types the address only. ThixSync tries, in this order: Thunderbird's autoconfig at the domain
(`autoconfig.<domain>/mail/config-v1.1.xml`, `<domain>/.well-known/autoconfig/…`), the ISPDB of Thunderbird
(`autoconfig.thunderbird.net/v1.1/<domain>`), the SRV records `_imaps._tcp` / `_imap._tcp` (RFC 6186), and last `imap.<domain>`
on 993. What it found fills the fields of the tab *Erweitert*, where they can be changed. A test (`ConnectionService.TestAsync`)
signs in and lists the folders.

## 2. A message as a file

The engine matches files by their path. So the path of a message must be the same on every server and in every folder of a NAS,
and it must come from the message alone, not from a UID or anything else a server gives it.

```
<folder>/<yyyy-MM-dd HHmm> <subject, shortened> ~<id>.eml
Posteingang/2026-12-09 1432 Angebot Heizung Wartung ~3f9a1c07d2.eml
```

- `<yyyy-MM-dd HHmm>` is the `Date:` header in UTC (missing: the INTERNALDATE). It sorts the folder by time in Explorer and Finder.
- `<subject>` is the `Subject:` header, decoded, cut to 60 characters, with the characters left out that some storage does not
  allow (`StorageCapabilities.InvalidNameCharacters` of all types together, so the name is the same everywhere).
- `~<id>`: the first 10 hex digits of SHA-256 over the normalised `Message-ID` (brackets and case removed, as MatMail's
  `NormalizeMessageId`). Without a Message-ID: over `Date`, `From`, `To`, `Subject` and the size of the body. The id makes the
  name unique; date and subject are only there for people.
- Two messages with the same id in one folder (the same mail filed twice): the second is a **duplicate**. The run reports it as
  *Duplikat übersprungen* and copies it once. imapsync does the same by default.

The content is the message exactly as the server returns it (`BODY.PEEK[]`, RFC 5322), so it opens in Outlook, Thunderbird, Apple
Mail and MatMail (which takes `.eml` dropped onto it).

### 2.1 Messages never change

On IMAP the bytes of a message cannot change. A changed message is a new one with a new UID. A new storage feature says so:

```csharp
/// <summary>A file never changes: the same path is the same content (mail). The planner compares only names and never
/// reports "changed on both sides" because two servers state different sizes for the same message.</summary>
ImmutableFiles = 256,
```

This is needed because the sizes servers state (`RFC822.SIZE`) differ for the same message (line ends, Exchange's own
counting). Without the feature a first run IMAP → IMAP would see a conflict for every message. When one side has
`ImmutableFiles`, the planner treats a file that exists on both sides as *in step*, apart from its flags (section 3).

## 3. Flags travel next to the message

Read, starred, answered, forwarded, draft, Gmail labels and IMAP keywords (`$Label1`, `$Forwarded`, `$Junk`…) are not part of
the bytes. They change all the time. If they were in the file name, every "marked as read" would look like a rename.

- A new optional interface for storages that have such data:

  ```csharp
  // StorageEntry gets two optional members, filled by ListAsync/GetAsync of such a storage:
  public string? Tags { get; init; }               // normalised, sorted, ';'-joined: "seen;flagged;answered;draft;forwarded;label:<name>;kw:<keyword>"
  public DateTimeOffset? ReceivedAt { get; init; } // the INTERNALDATE of a message

  /// <summary>A storage whose files carry tags beside their content (mail flags, Gmail labels).</summary>
  public interface IItemTags
  {
      /// <summary>Replaces the tags of a file (the content stays as it is).</summary>
      Task SetTagsAsync(string path, IReadOnlySet<string> tags, CancellationToken cancellationToken);
  }
  ```

- The planner gets one new action, `UpdateTags` (numbers are stored: `10` on the target, `11` on the source). It applies when the
  content is in step and the tags differ. *Two-way*: the side whose tags changed since the state wins; both changed means a union
  for `seen`/`flagged` and the newer side for the rest, never a conflict for a flag. *Mirror* and *Backup*: the source wins.
  The state (`JobStateStore`) keeps the tags of each side as it keeps size and time.
- **On a file storage** (NAS, OneDrive, S3, this computer …), which has no tags, the engine keeps them in a readable file per
  folder: `<folder>/.mailbox.json` with `{ "<file name>": { "tags": [...], "received": "2026-12-09T13:32:11Z" } }`. It is written
  after the messages of the folder, atomically, like every file. It is what a restore reads to set the flags again. Without it a
  restore still works, the messages simply arrive unread. The file storage also gets the INTERNALDATE as the file's modification
  time where it can (`SetModifiedTime`).
- Writing **to** a mailbox: `APPEND` with the flags and the INTERNALDATE from the source (or from `.mailbox.json`), so a restored
  or migrated message has its old date in the list and not today's.

This is the only part of the plan that is not plain file sync. It stays small because it is one optional interface and one action,
and every other storage ignores it.

## 4. The IMAP storage

`Storage/Providers/Mail/ImapStorage` (MailKit, the library MatMail and MatAi use already). Rules beyond those of every storage:

| Operation | On IMAP |
|---|---|
| `ListAsync` | `LIST` (with `SPECIAL-USE`), then per folder `UID FETCH 1:* (UID RFC822.SIZE INTERNALDATE FLAGS ENVELOPE)`. The name of each UID is kept in a cache per folder and UIDVALIDITY in the job's state folder, so later runs fetch envelopes only for new UIDs. Gmail: `X-GM-LABELS` too. |
| `IChangeFeed` | `STATUS (UIDNEXT MESSAGES HIGHESTMODSEQ)` per folder: "anything new?" without a listing (CONDSTORE where the server has it). That is what *run on change* uses with the poll interval. |
| `OpenReadAsync` | `UID FETCH <uid> BODY.PEEK[]`: the message is never marked as read by a backup. |
| `WriteAsync` | `APPEND` with flags and INTERNALDATE (atomic on the server). Before a retry: `UID SEARCH HEADER Message-ID <id>`, so an APPEND whose answer was lost does not make a duplicate. Returns the entry with the new UID (`APPENDUID`, UIDPLUS). |
| `CreateFolderAsync` | `CREATE`, with the server's separator and the modified UTF-7 of folder names. |
| `MoveAsync` | `UID MOVE` (RFC 6851; without it `COPY` + `\Deleted` + `UID EXPUNGE`). It makes *DetectMoves* work: a message filed into another folder moves on the other side too. |
| `DeleteAsync` | a message goes **to the trash of the mailbox** (`\Trash`), never `EXPUNGE` outside the trash. A folder is deleted only when it is empty. |
| Capabilities | `ImmutableFiles`, `Move`, `RealFolders`, `ChangeFeed`, not `SetModifiedTime` (the INTERNALDATE is set by `APPEND`, not afterwards); `MaxParallelism` 4 (providers limit IMAP connections per account: Gmail 15, Microsoft 365 about 20, small hosters 5–10); `MaxFileSize` 0, the server refuses what it does not take. |

Errors map to `StorageErrorKind` as everywhere: `NO [AUTHENTICATIONFAILED]` → Authentication, `[OVERQUOTA]` → QuotaExceeded, `[LIMIT]`/`[UNAVAILABLE]`/
Gmail's "Too many simultaneous connections" → RateLimited (the `AdaptiveLimiter` lowers the parallelism), a dropped connection → Transient.

### 4.1 Versions on a mailbox

`.thixsync/versions` has no place on a mailbox (an IMAP folder `.thixsync` would be seen by every mail program). On a mail storage
**the trash is the version**: what a Mirror or Two-way job deletes there goes into the mailbox's trash, where the user sees it in
any mail program. The option *Versionen behalten* is shown as *In den Papierkorb des Postfachs* for a mail target. On the file side
of a mail job versions work as always.

## 5. Folder names between providers

Every provider names its special folders differently: *Gesendete Elemente* (Microsoft), *Sent*, *Gesendet*, *[Gmail]/Gesendet*,
*INBOX.Sent* (Courier). With `SPECIAL-USE` (RFC 6154, otherwise known names in German and English) the IMAP storage shows the
special folders **under fixed names**, the same on every side:

| Fixed name | IMAP |
|---|---|
| `Posteingang` | `INBOX` |
| `Gesendet` | `\Sent` |
| `Entwürfe` | `\Drafts` |
| `Papierkorb` | `\Trash` |
| `Spam` | `\Junk` |
| `Archiv` | `\Archive` |

The other folders keep their names below these, with `/` as the separator. So `Gesendete Elemente` at Microsoft 365 meets `Sent`
at Strato as `Gesendet` without a mapping table. A job can still map any folder to any other with its folder pairs.

**Gmail**: Gmail shows each label as a folder and a message with three labels three times. The Gmail storage therefore lists only
the folder with `\All` (`[Gmail]/Alle Nachrichten`, the name depends on the account's language) and puts each message into the folder of its **first user label** (`Posteingang` for `\Inbox`,
`Archiv` for messages with no label). All labels travel as tags `label:<name>` (section 3). To Gmail: `APPEND` into the folder,
then `STORE X-GM-LABELS`. From Gmail to a plain IMAP server a message lands once, in the folder of its first label; the
other labels stay in `.mailbox.json` or as IMAP keywords where the target allows them.

## 6. What a user does with it

All of this is an ordinary job. Only the job form gives mail its own hints.

| Purpose | Job | Remarks |
|---|---|---|
| **Backup of a mailbox** | IMAP → NAS / OneDrive / S3 / this computer, mode *Backup*, daily or *bei Änderungen* | Readable `.eml` files plus `.mailbox.json` per folder. Nothing at the provider is touched or marked as read. A message deleted at the provider stays in the backup. |
| **Restore** | the Restore page (section 7), or the same pair the other way round, mode *Backup* | Messages come back into their folders with date and flags. What is already there is not doubled (same name). |
| **Migration mailbox 1 → mailbox 2** | IMAP → IMAP, mode *Backup*, *Analyse* first | Run it once (the bulk, hours for large boxes), switch the MX records, run it again until no new mail arrives at the old box. Every later run copies only what is new. Mode *Mirror* only when the target should become an exact copy (it deletes into the target's trash). |
| **Two mailboxes in step** | IMAP ↔ IMAP, *Two-way* | Possible, rarely wanted. |
| **Many mailboxes at once** (a company move) | one job per mailbox, or the CLI | `thixsync-cli import` with a JSON of the jobs; the passwords come after with `thixsync-cli connections` (or a CSV import as a later step). |

The **Migration** case also gets a short assistant on the jobs page, *Postfach umziehen*: old account, new account, the folders on
both sides as the preview shows them (fixed names, counts, sizes), then *Analyse* and *Starten*. It creates an ordinary Backup job
and its two connections. Nothing in it is special afterwards.

## 7. The Restore page (for every backup, not only mail)

Restoring is missing for files today too, so it is built once for all jobs.

- Where: *Synchronisationen › <job> › Wiederherstellen* (a new tab in `JobDetailsPage`, for jobs of mode Backup and for jobs that keep
  versions), and the entry *Wiederherstellen …* in the menu of a job card.
- What: a tree of the **backup side** (the target of the job), with search, like the preview. For each file its versions from
  `.thixsync/versions/<stamp>/…` (date of the run, size). Folders and files are ticked.
- Where to: **the original place** (the source of the job, the folder of its pair) or **another place** (any connection and folder,
  e.g. a new mailbox or the desktop).
- How: an existing file at the destination is **never overwritten without asking**. The choices are *überspringen* (default),
  *als Kopie daneben* ("name (wiederhergestellt 2026-12-10).ext"), *ersetzen* (the replaced file goes into the versions there).
- Technically a restore is a one-off run of the engine with a plan made for it (backup side → destination, mode Backup, only the
  ticked paths, from the chosen version). It runs with progress and protocol like every run (`RunTrigger.Restore`) and is listed in
  *Protokolle*.
- CLI: `thixsync-cli restore <job> [--path <p>]… [--version <stamp>] [--to <connection>:<folder>] [--existing skip|copy|replace] [--preview]`.

**Not in the first step: "the whole state as it was on 3 December".** The backup keeps every file and old versions, but not which
files existed at a moment. A file deleted at the source on 1 December is still in the backup. A true point in time needs a small
manifest per run (`.thixsync/runs/<stamp>.json`, the paths that existed). It is section 11, question 5.

## 8. Policies, sync, safety

- New policy **`DisableMail`**: no mail connections as source or target (`AccessPolicy`, the type picker hides the group).
  `DisableCloudStorage` does not cover mail, because a company may forbid Dropbox and still want its mail backed up.
- `DisableDelete` applies to mailboxes as to files: no message goes to the trash.
- The safety limit against mass deletions counts messages like files.
- MatCloud: mail connections sync like the others, **without** password or token. A mail backup job runs on its `RunsOnDevice` only.
- The protocol never contains a subject or an address above the debug level. Like paths, they are personal data. The run shows
  folder names and counts.

## 9. Calendars and contacts (later, same pattern)

"Postfächer etc." also means calendars and address books. They fit `IStorage` even better than mail. **CalDAV** (an event = an
`.ics` file, its ETag is its hash) and **CardDAV** (a contact = a `.vcf`) are WebDAV with fixed folders. A later step adds the types
*Kalender (CalDAV)* and *Kontakte (CardDAV)* in the E-Mail group (iCloud, Nextcloud, Google, Microsoft 365 via Graph, mailbox.org,
Posteo). Unlike mail, events change, so they are ordinary files with `CompareContent` by ETag.

## 10. Not in this concept

- POP3 (no folders and flags; MatMail does it on the server side).
- Exchange on-premises via EWS, Outlook PST/OST files, mbox import and export (an mbox export of a backup folder is a small later
  step if wanted).
- Server-side copying between two mailboxes. Every message goes through the computer once, which is what imapsync does too.
- Moving the MX records or DNS. That stays with the user or MatMail.

## 11. Decisions for the owner

1. **Names of the messages** as in section 2 (`2026-12-09 1432 Betreff ~3f9a1c07d2.eml`)? *Recommendation: yes.* Date and
   subject make a backup folder readable without a mail program; the id makes it safe.
2. **Flags in `.mailbox.json` per folder** on a file storage (section 3)? The alternative is Maildir file names (`…:2,S`), where a
   name change for every "read" would look like a rename. *Recommendation: `.mailbox.json`.*
3. **Special folders under fixed German names** (section 5)? *Recommendation: yes.* It is what makes a migration between two
   providers work without a mapping table.
4. **Gmail with an app password first**? The OAuth scope `https://mail.google.com/` is *restricted* at Google. A public app needs
   Google's verification **and** a yearly security assessment (CASA). Without it, only 100 test users can sign in. An app password works
   today for every Gmail account with two-step verification. Google Workspace admins can switch app passwords off. *Recommendation:
   app password in step 1, OAuth only if Gmail is wanted by many.* Microsoft 365 needs OAuth either way and gets it in step 1. The
   existing Microsoft registration just needs the IMAP permission added.
5. **Point-in-time restore** (section 7, a manifest per run)? *Recommendation: not in the first step.* Restore files and versions
   first, and add the manifest when a whole state is really wanted.
6. **The assistant *Postfach umziehen*** (section 6)? *Recommendation: yes, small.* It only creates an ordinary job.

## 12. Steps

| Step | What | Tests |
|---|---|---|
| 1 | **Engine:** `ImmutableFiles`, `IItemTags` + `StorageEntry.Tags`/`ReceivedAt`, `PlanAction.UpdateTags`, tags in the state, `.mailbox.json` on file storages | against `MemoryStorage` with tags: in step by name, flags both ways, union, Mirror/Backup source wins, `.mailbox.json` written and read |
| 2 | **IMAP storage:** connection type, autoconfig, names, listing cache by UIDVALIDITY, APPEND/MOVE/trash, special folders, error mapping, change feed; MailKit as a package; self test of the trimmed program | an in-process `FakeImapServer` (LIST/SELECT/STATUS/UID FETCH/APPEND/UID MOVE/UID STORE/EXPUNGE, quirks of Gmail and Microsoft switchable), as `FakeWebDavServer`. No Docker, no real accounts |
| 3 | **UI:** group E-Mail in the picker, fields, test, mail hints in the job form (trash instead of versions), the preview with mail names; snapshots with a sample mailbox | UiTests headless |
| 4 | **Restore page** for all jobs + `thixsync-cli restore` + `RunTrigger.Restore` | engine tests (skip/copy/replace, versions, other destination), UiTests, CliTests |
| 5 | **Microsoft 365** (XOAUTH2 with the existing registration) and **Gmail** (app password, labels) | FakeImap with the Gmail extensions |
| 6 | **Assistant *Postfach umziehen***, `DisableMail`, README and CLAUDE.md | UiTests |
| later | CalDAV/CardDAV, Gmail OAuth, point-in-time restore, mbox export | |

Steps 1–4 already give a working mail backup and migration for every IMAP provider, and a restore for every job.

## 13. As built (2026-12-10)

All steps 1–6 are on `feature/mail`. The code says it best; these are the places where it differs from the sections above:

- **No `StorageEntry.ReceivedAt`.** The modification time of a message *is* its arrival (INTERNALDATE): the IMAP storage lists it so,
  `APPEND` sets it, the file side keeps it as the file's time and – for storages that cannot set times – as `received` in
  `.mailbox.json`. One field less, the same result.
- **One action `UpdateTags` (10)** with the new tags of each side (`PlanItem.SourceTags` / `TargetTags`), not two numbers.
- **The flags merge per tag, three ways** (`ItemTags.Merge`): what one side added or removed since the last run goes to the other
  side; when both changed the same tag differently it stays. That replaces "union for seen/flagged, the newer side for the rest" –
  it is simpler and never loses an "unread" that was set on purpose.
- **`IItemTags.KeepableTags`:** a tag the other side cannot keep is no difference (labels only on Gmail, IMAP keywords only where the
  server allows them – PERMANENTFLAGS `\*`, not on Exchange). Otherwise every run would set the same flags again.
- **The trash of a mailbox is not listed** (it is the mailbox's versions; a Mirror would otherwise empty it), nor Gmail's Spam (it is
  not in "All Mail").
- **Gmail:** the folder of a message is Posteingang (label Inbox), else its first own label (sorted), else Entwürfe, else Gesendet,
  else Archiv. Moving a message from one folder to another changes its labels. Writing into Gmail first looks for the Message-ID in
  "All Mail": Gmail keeps one message per Message-ID anyway.
- **Microsoft 365** asks for `openid email` besides `IMAP.AccessAsUser.All`: an Outlook token cannot read Graph's `/me`, the account
  comes from the id token. The app registration needs the IMAP permission added (docs/APP-REGISTRIERUNG.md).
- **Finding the server:** a table of the common providers (no network), the domain's autoconfig, Thunderbird's ISPDB, then
  `imap.`/`mail.` + domain on 993. The SRV records of RFC 6186 are not asked (.NET has no SRV lookup; the others cover it).
- **CLI:** `thixsync-cli restore <job> [path …] [--version <stamp>] [--to <connection>:<folder>] [--existing skip|copy|replace]
  [--pair <n>] [--preview] [--json]` – the paths are arguments, `--pair` picks the folder pair.
- **Restore** never deletes at the destination; "Ersetzen" moves the replaced file into the destination's `.thixsync/versions`
  (a mailbox keeps it itself). The point in time (section 11, question 5) is not built, as decided.
- **New policy `DisableMail`**, new run trigger `Restore` (5), the state of a job has the columns `SourceTags`/`TargetTags`
  (schema 2; an older state gets them when it is opened).
- **Not yet tried with real mailboxes.** The tests run against `FakeImapServer` (MailKit speaks real IMAP with it, Gmail's
  extensions and XOAUTH2 included); a first run against Strato/Gmail/Microsoft 365 is the next thing to do. MailKit and MimeKit are
  in the setup now (ThixSync.exe 57 MB, trimmed); the self test of the published program reads and names a message with them.
