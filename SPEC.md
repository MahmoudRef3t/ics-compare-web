# ICS COMPARE - Web: specification, version 1

A C# ASP.NET Core MVC web app that compares the schema of two SQL Server databases and generates the script that makes the target match the source.

Schema only. Data is never read, never compared and never scripted.

Working title: Schema Compare. The product name is the owner's to choose and is not fixed here.

---

## 1. What is compared

Objects are matched by schema, name and type. `dbo.Orders` and `sales.Orders` are different objects. Matching is case-insensitive on names because SQL Server object names are, but the stored text is compared as it is.

| Type | What is compared |
| --- | --- |
| Tables | Columns: name, ordinal, data type with length / precision / scale, user-defined type, nullability, default constraint (name and expression), identity (seed, increment), computed column (expression, persisted), collation when it differs from the database default, rowguid, sparse. Primary keys, unique constraints, foreign keys (columns, referenced table and columns, ON DELETE / ON UPDATE), check constraints (definition, trusted flag), non-constraint indexes (unique, key columns with direction, included columns, filter). |
| Views | Definition text, SCHEMABINDING, WITH CHECK OPTION. |
| Stored procedures | Definition text, a separate flag when the parameter list changes, and the module's ANSI_NULLS and QUOTED_IDENTIFIER settings. |
| Functions | Definition text, scalar / inline table-valued / multi-statement table-valued, return type. |
| Triggers | Name, parent table or view, INSTEAD OF vs AFTER, enabled or disabled, definition. |
| Sequences | Data type, start, increment, minimum, maximum, cycle, cache. |
| Synonyms | The base object each points to. |
| Permissions | Object, schema and database level grants and denies by principal name, with state (GRANT, DENY, GRANT WITH GRANT OPTION). A principal that exists on only one side is reported as a warning and is never scripted, because the statement would fail on the server. |

Code comparison normalises line endings and trailing whitespace. An "ignore formatting" toggle (on by default) also ignores indentation and blank lines. Comparison is always case-sensitive, so a change inside a string literal is a real change. Hashing happens in the application, never with server-side `HASHBYTES`, which silently truncated large modules on servers older than SQL Server 2016.

Nothing is ever shown as identical unless it was read and compared. An object that could not be read is reported as Failed and excluded from the Same count.

---

## 2. Reading a large database without hanging

The reference database is the owner's: 575 tables, 3,240 stored procedures, 83 views, 14 functions, about 5.5 million characters of procedure code.

Three phases. The progress bar is driven by real totals from phase 1, never by a guess.

1. **Counts.** One light query per object type against the system catalogs, returning ids and names only. A few thousand rows, under a second. This fixes the exact totals that the type list shows before any code is read.
2. **Definitions.** Code objects are read in batches of 100 by object id, streamed with `CommandBehavior.SequentialAccess`, with at most 4 batches in flight per database (configurable 1 to 8) on one connection each. No single query ever asks for all 3,240 procedure bodies. The two databases are read in parallel with separate progress.
3. **Compare.** In memory. Hash first, full text only where the hashes differ.

Rules that keep the counts honest:

- A type's counter increments only when that object's metadata is fully in hand, so the number on screen is objects read, not rows returned.
- Every type shows `read / total` and `failed`. Failed is a filter you can click.
- A batch that fails after one retry marks its objects as Failed with the server's own message and the run continues. Nothing is dropped silently.
- Stop cancels the commands and keeps what has been read.
- Reading is metadata only: no table scans, no data reads, so there is no lock or blocking risk on a production database.
- The snapshot stays in server memory for the session. Only if a database exceeds a configured cap does full text spill to a temporary folder, and diffs then read from there.

Targets, to be measured on a real server: names and counts within 2 seconds; all 3,240 procedures read within 30 seconds on a LAN; the page responsive with live numbers throughout.

---

## 3. How differences are presented

- **Summary strip.** Per state: Same, Different, Only in source, Only in target, Failed. Each cell is also a filter.
- **Object list.** Type filter with counts, state filter, name search that matches Arabic and English names. Each row shows the name, a state chip and a one-line change summary ("2 columns, 1 index").
- **Code objects** (procedures, views, functions, triggers): side by side, changed lines only, with a Show all toggle, line numbers on both sides, word-level highlight inside a changed line, synchronised scrolling, and copy for that one object.
- **Tables** are not a code diff. A table difference is a property grid: one row per sub-item (each column, index, key, constraint) with a Source column, a Target column and a chip for added, removed or changed. A changed row expands to the detail (`int NOT NULL` to `bigint NULL`). A Script tab beside it holds the statements for that one object.
- Renames are not detected in version 1. A renamed object appears as drop plus create.

---

## 4. The sync script

Generated from the diff in a fixed dependency order, in five groups: Drop, Create, Alter, Index and keys, Permissions. Each group collapses and shows its count.

Order inside the groups: schemas if missing, then sequences, tables, then their indexes and foreign keys, then views and functions, then procedures, then triggers, then permissions last. Where a dependency cannot be resolved the script falls back to alphabetical order and flags a warning on that object.

Destructive statements (drop table, drop column, narrowing a type, dropping an object that exists only in the target) are a separate subsection, excluded by default, each labelled with what it loses. Objects that exist only in the target are not dropped unless that box is ticked.

Actions: Copy all, Copy a group, Download as `.sql`, and Run on the target. Run opens a confirmation naming the target server, the database and the statement count. Continue-on-error is off by default, and the report lists every statement as done or failed with the SQL error beside it. A rehearsal option runs the whole script inside a transaction and rolls it back (SQL Server DDL is transactional), off by default. Comparing never writes anything; nothing runs unless Run is pressed.

Proof required before version 1 ships: take a test database, break it deliberately, run the generated script against it, compare again, and get a clean result.

---

## 5. Connections, credentials, and what a web app changes

Two panels, Source and Target: server and instance (or host,port), database, authentication (Windows or SQL Server), user, password, encrypt options, and a Test button on each.

A web app changes three things, and they are stated plainly in the product:

- The browser does not talk to SQL Server; the application server does. The machine running this app must be able to reach both SQL Servers, whichever device opens it.
- The password leaves the user's machine. It travels from the browser to the application server, so the app must be served over HTTPS.
- The password then lives in the application server's memory for the session, which is a shared place, unlike a desktop tool that can encrypt it per Windows user.

Therefore version 1 does not store passwords. They are entered per session, kept in memory only, never written to disk or to a database, never logged, and dropped when the session ends or after 30 minutes idle. There is no "remember password" option. The settings file keeps server and database names only.

Deployment guidance built into the product: run the app on one machine behind IIS or Windows authentication, ideally with Windows authentication to SQL so no password is typed at all. SQL logins need only `VIEW DEFINITION` on both databases; the target needs DDL rights only when Run is used, so a compare-only login plus an explicit one for Run is the safer arrangement. A compare-only mode hides Run. The app binds to localhost unless deliberately configured otherwise, because anyone who can reach it can point it at any SQL Server it can reach.

All SQL is built on the server with parameters and `QUOTENAME` for identifiers. Nothing typed in the browser is concatenated into SQL. Connection strings never appear in a URL.

---

## 6. Out of scope for version 1

- Data comparison, row counts, data scripts. Permanent, not deferred.
- Server level: logins, server roles, linked servers, Agent jobs, backups, replication, credentials, endpoints, availability groups.
- Database level: compatibility level, collation, recovery model, files and filegroups, Service Broker, full-text catalogs, XML schema collections, CLR assemblies, database DDL triggers.
- Extended properties. Columnstore, XML, spatial and full-text indexes, and memory-optimised or temporal table internals, are listed and marked "not compared" rather than silently shown as identical.
- No rename detection, no saved connection profiles, no run history, no scheduling, no email reports, no multi-user, no three-way merge, no git integration.
- No screen comparison. SQL Server 2012 and later; Azure SQL with caveats.
- Search inside procedure code is version 1.1.

---

## 7. Interface system

The interface is built from tokens, not by eye. Every value below is the only value allowed for its job.

**Spacing.** One scale: 4, 8, 16, 24, 32.

| Token | Value | Used for |
| --- | --- | --- |
| `--space-1` | 4px | gap between a label and its value, chip padding |
| `--space-2` | 8px | row padding, gap between controls in a row, table cell padding |
| `--space-3` | 16px | page gutter, gap between blocks, card padding |
| `--space-4` | 24px | gap between major sections |
| `--space-5` | 32px | page top and bottom |

**Grid.** Page gutter 16 on every side. Three fixed columns inside the work area: object types 208, object list 340, detail flexible. Row height 32. Card radius 5. One 1px border everywhere.

**Type scale.** 11 caption and chip, 12 secondary and table body, 13 body and control, 16 summary numbers, 20 page numbers. Line height 1.45 for text, 18px fixed for code. Monospace 11.5 for SQL and identifiers.

**Colour.** Light is the default; dark is tuned separately rather than inverted.

Neutral ramp, light: `#eceef2` page, `#ffffff` panel, `#f6f7f9` panel header, `#d4d8df` border, `#e6e9ee` divider, `#1b1f24` text, `#69717d` muted.
Neutral ramp, dark: `#0f1216` page, `#171b21` panel, `#1c2229` panel header, `#2b323b` border, `#242b33` divider, `#e5e9ee` text, `#98a2b0` muted.
Accent, used only for the primary action and the current selection: `#1f5fd0` light, `#6ea2ff` dark.

Four semantic pairs, text on tinted background, the same four colours in the object list, the summary strip, the code view and the script groups:

| Meaning | Light | Dark |
| --- | --- | --- |
| Added (only in source, missing in target) | `#0d6e66` on `#e5f3f1` | `#4ecdc4` on `#122b29` |
| Changed (different) | `#a95400` on `#fbf0e1` | `#e0a44a` on `#2c2314` |
| Removed (only in target) | `#a4262c` on `#faeae9` | `#ef8686` on `#2b1616` |
| Failed (could not read) | `#6b21a8` on `#f2eaf9` | `#c79bf0` on `#241a30` |
| Same (neutral) | `#5c6470` on `#eef0f3` | `#98a2b3` on `#232a33` |

Code line backgrounds: added `#e9f6ee` light / `#14291d` dark; removed `#fbeaea` / `#2b1517`; word highlight `#fff1c9` / `#4a3c1a`. Every combination above is checked to stay at or above 4.5:1 for body text and 3:1 for borders and chips.

---

## 8. How it is tested

1. **Engine, on a real server.** Two databases created from a fixture with realistic tables, keys, indexes, constraints, views, functions, triggers and several hundred stored procedures, so batching and counters are genuinely exercised. Measured: time for counts, time to read all procedures, and whether the on-screen counts match the catalogs exactly.
2. **Fidelity.** A deliberately broken copy of the target: a changed column type, a dropped index, a modified procedure body, a missing view, an extra procedure, a changed permission. The compare must find every one of them, and the failure list must be empty.
3. **The script fixes the target.** Run the generated script against the broken database, compare again, and require a clean result. This is the only proof that matters.
4. **Scale.** The same run against a schema of 3,000+ procedures to confirm the batching, the live counts and the absence of hangs.
5. **Screens.** Real screenshots of the running app in all three states, light and dark, at 1366 wide and at full width, checked side by side for identical gutters, card padding and alignment.

No passwords are written to disk, to a log or into the repository. Test databases use throwaway credentials supplied by the environment, never committed.
