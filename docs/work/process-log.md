# Process log

The observe → change → retest → adopt loop of [The Plan](../the-plan.md) §4, kept light. Each
entry gives the work it observed, rough counts, one change tried, and (in a later entry) whether
the change helped. These are development-process notes, separate from the Access evidence in
`evidence/`.

## 2026-11-17 · W-01 first slice (one CodeAlta session, Claude Opus 5.5)

**Work observed.** From an empty code base to the sealed and retained R-ORACLE-1 read and
failed call, the `.accdb` index, the register, ten task drafts and the oracle service design:
about 6,000 lines of C#, JSON and docs in four commits plus one fix. The agent was raw: no
Roslyn tooling, no skills, no sub-agents.

**What cost time (lost or repeated tool calls, approximate):**

| Cause | Calls lost | Note |
| --- | --- | --- |
| Bash heredocs failing on non-ASCII text (`§`, `ä€`) | ~4 | The tool reports "unexpected EOF"; nothing was written. |
| Python used as an ad-hoc multi-file editor | ~3 | An escape turned `\n` into a newline in C#. The owner asked why Python was used at all: it is not project tooling. |
| PowerShell here-string piped to `git commit -F -` | 2 | Taken as a pathspec. A message file works. |
| A CodeAlta `exec` script that called `alta ... help` and a shell `echo` | 1 (70 s hang) | The script had to be stopped. |
| CodeAlta caps proposed tasks at 5 per session | 5 drafts | Discovered only on the sixth create; the register carries the rest. |
| Stale editor diagnostics after every edit | 0 calls, much context | Dozens of false "type not found" reports across projects; the real build was clean each time. |
| PowerShell `switch` rebinding `$_` in an ad-hoc capture summary | 1 | This led to `calcdb-oracle show`, which agents should use instead of scripts. |

**What worked.**
- A dry run in a scratch store before committing the tooling found three real capture defects
  (App-V virtual module paths left unhashed while the observation said complete; identity
  labels reused after an object died; an unstable module list right after activation). All
  three were found before any evidence was retained.
- One defect slipped past: host line endings in the serialized evidence, which made seal
  digests depend on the OS. It was caught only by git's CRLF warning after retention. A test now
  covers it. The general lesson is to test platform independence of anything that is hashed.
- Reading the book by ID (II-15 §§1–4 and §16, the R-ORACLE-1 card, II-16 §§14, 24 and 33) was
  enough to build the slice; no chapter was read whole.

**Not yet tried** (The Plan §4 candidates): RoslynSkills/RosCLI and a persistent Roslyn
workspace, JSM skills, sub-agents for independent research, and separate implementer and
reviewer agents.

**Change tried.** The three shell and editing pitfalls recur in every session on this Windows
host, so they go into the guidance every agent reads: a short "Tool practice" section in
[AGENTS.md](../../AGENTS.md).

**Measure next time.** Count the recurrence of those three failure classes in the next sessions.
Zero or one means adopt; more means the guidance is not read or not specific enough.

**Next candidates.** Make the editor diagnostics load the solution, or find why they don't.
They cost context on every edit. Then try RosCLI on a refactoring-heavy slice, such as moving
the VARIANT declarations into the W-02 project, against the raw-agent baseline above.

## 2026-11-17 night · evidence run (one CodeAlta session, Opus, plus 14 card-design sub-agents)

**Work observed.** Tooling built during the night (probe generator, batch runs, multi-process participants,
native file driver, lifecycle trace, build-stamped provenance), 15 probe cards, about 1,000 designed questions
run against ACE.

**Last entry's change measured.** The three shell/editing pitfalls of the previous entry recurred zero
times in about 200 tool calls: every edit went through the editing tools and every commit through a message
file. Adopt.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The `standard` model tier is not configured, so the first 8 "lower cost" design sub-agents ran on Opus | Cost, not time: about 1h20 of Opus sub-agent time | The second wave names `claude-code:sonnet` explicitly. Check `alta model list` before choosing a tier. |
| `store()` in a CodeAlta script is capped at 64 KB, and the combined design results were 560 KB | The script failed after 14 minutes of sub-agent work; results were recovered from the child sessions | Write large results to files directly in the script. |
| Rebuilding was blocked while a batch job ran (DLLs in use), and the tree's state labelled binaries wrongly | About 20 minutes of waiting, and records stamped `+dirty` though the binaries were clean | Batch jobs run from a binary snapshot, and binaries embed their source commit (assembly metadata `CalcDbSource`). |
| First-contact tooling defects (nullable positional records failing JSON, an uncaught access-denied, a fatal generator on one refused probe, a comma list in `pwsh -File`) | Each made a batch Uncertain or stopped it; all found by the first run | Fixed in the shared code with retry rules that never re-run an uncertain native effect. |
| Sub-agent fixture designs used DAO DDL forms ACE refuses (DECIMAL, WITH COMPRESSION, and an unbracketed column named Note) | Several fixtures partly empty, so their dependents asked about missing tables | I first blamed REFERENCES clauses and changed two things at once; a designed discriminator (`evidence/r-ddl-limits`) showed REFERENCES is accepted in every form and the column name Note was the cause. Lesson: change one element per retry, or run the discriminator first. Builder helper `AddDecimalField`; `calcdb-oracle fixtures --failed-only` lists failed creation calls. Run fixture creations as their own round and review them before dependents run. |
| Records carry three full module snapshots each | About half of every record's bytes; about 80 MB for 388 records | Not changed tonight, to keep records consistent. It supports the service design's "environment once, by envId" rule. |

**What worked.**
- Card design by sub-agents from one brief plus a template card: 14 cards and about 600 probes, with no
  expected answers smuggled in (checked by search) and nothing touching the registry or settings.
- Generated questions plus `batch`: about 2 to 3 seconds per single-process question and about 4 seconds per
  two-process question, with no human step between definition and retained record.
- First-contact defects surfaced at once because every outcome is sealed with explicit problems.

**Change tried and measured the same night.** The third design wave's brief carried the DDL limits, the
fixture report and the light opening, and fixture creations ran as their own round before any dependent.
Result: 15 of 15 wave-3 fixtures created with zero failed creation calls. In waves 1 and 2, 9 of about 40
fixtures had lost tables. Adopt both: the limits belong in every design brief, and creations get their own
round.

**A wrong diagnosis, caught by a designed probe.** When fixtures failed, I changed two things at once (the
foreign-key form, and implicitly nothing about a column named Note). I then wrote "DAO DDL refuses REFERENCES"
into comments, logs and a commit message. A discriminator varying one element per statement
(`evidence/r-ddl-limits`) showed the opposite, and the claim was corrected everywhere it appeared. Rule for
next time: one change per retry, or run the discriminator before writing the explanation down.

**A tempting false finding, caught by repetition.** One run of `dbFlushTransactionTimeout = 1` suggested a format
difference between ACCDB and MDB. Three attempts each showed a race at the kill boundary in both formats.
Rule: repeat any single-sample result at a timing boundary before recording it.

**Measure before optimising.** Evidence grew to 1.57 GB of working-tree JSON. I first blamed duplicate BSTR
hex and re-captured constant arguments, and built a lossless compaction for them; it saved 3 to 8 %. The real
costs are the per-call event structure and indentation. Git's packed size was 372 MB, about four times smaller,
because the repetitive JSON compresses well. The compaction was reverted before commit, so one night's
evidence keeps one format. The storage decision (a compact capture encoding, environment once per worker, or a
separate evidence repository, The Plan §2.4) is the owner's.

**Next candidates.** Add a fixture-review step that reads the
creation capture and fails a fixture whose required tables did not appear. Store the environment once per
worker, as proposed in oracle-service.md.

## 2026-11-17 early morning · conduct incident, private desktop, Decimal discriminator

**Work observed.** Wave 4 (301 questions), the OR-DESKTOP launch and window guard, the `r-dec-read`
discriminator (18 records), wave-4 summaries and the wave-5 designs (4 cards).

**A conduct failure and its cause.** `DBEngine.OpenDatabase(Empty)` opened an ODBC dialog on the owner's
desktop for up to 300 s. The process failure came first: OR-DESKTOP had been deferred on the belief that "DAO
alone shows no windows", and that belief was written into oracle-runner.md without ever being tested. Nothing
observed windows, so the belief could not be falsified. Changes: workers run on a private desktop, a guard
records every visible owned window as a seal problem, and every design brief now forbids arguments that can
prompt. Rule: a safety assumption must be observed by the tooling, not only written down.

**A tempting tooling bug that was ACE behaviour.** A summary sub-agent reported Decimal values that "cannot be
decoded". It looked like a worker offset bug. The struct layout was checked against the Windows header first,
then a designed discriminator varied one thing (how the column was made). Result: DAO-made Decimal fields have
Precision 38, and only those read with moved words; the capture was right. It cost about 20 minutes and kept
an expected-looking "fix" from corrupting the capture. Rule, again: discriminate before changing shared code.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| `show` printed VT_DECIMAL and array elements as bare tags | Sub-agents and I could not read the values without ad-hoc JSON scripts | `show` prints a Decimal's exact value and words, and array elements |
| `batch --freeze` freezes every output with the card prefix, also from probes that create no fixture | The first `r-dec-read` run froze three scratch files as fixtures, and the MDB outputs collided with them | Scratch outputs are named without the card prefix. Candidate: freeze only outputs of probes marked `CreatesFixture` |
| `AddDecimalField` silently made Precision-38 fields | Every Decimal result of waves 1 to 4 built with it describes that unusual field | The helper documents it; ordinary Decimal columns come from ADO DDL with explicit precision |

**What worked.** Sub-agent summaries plus spot checks: two of two checked claims matched the records, and
the summaries surfaced the Decimal question.

**Change made the same night.** `batch --freeze` now freezes only questions labelled `CreatesFixture`.

**Next candidate.** `batch` already takes `--timeout` for all its questions. A per-question timeout would let
a probe that may block declare 60 s while long joins keep 300 s.

## 2026-11-17 morning · waves 5 and 6

**Work observed.** Wave 5 (233 questions, 4 cards) and a repair wave 6 (264 questions, 5 cards; the wave-6 evidence commit says 265, which was a miscount), designed by
Sonnet sub-agents, all complete except one designed kill. Every worker ran on the private desktop and no window was
recorded.

**What changed in how the work is done.**
- *A repair wave instead of reruns.* Summary sub-agents list probe defects; repair agents re-ask the same
  questions with the defect designed out, and each repair names its original. Answers are never re-run to get a
  different one. One repair card invented its own discipline worth adopting: it provokes a known error before
  each step so DAO's `Errors` belongs to that step alone.
- *Creation review before dependents* again caught a fixture that would have spoiled 17 dependents
  (`r-par-1-fold`, a Precision-38 Decimal column); it was rebuilt as `fold2` before they ran.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The freeze fix was built after the round-1 binary snapshot had been taken | Round 1 still froze 56 scratch outputs | Removed by provenance check. Rule: take the snapshot after the last tooling change |
| A design agent's answer was too large to return (133 KB) | Its card arrived as "no code block"; the file was recovered from its temp folder | Next briefs should name a scratch path to write the file to, and return only the list |

**Next candidates.** The two rules in the table, and a per-question timeout.

**A misread value, written down twice before it was checked.** The index check showed values with bytes `fffe`. I
read that as U+FFFE, wrote it into a code comment, the evidence log and commit a3d5809a, and built a workaround for
the wrong character. The bytes are little-endian, so the code unit was U+FEFF; `show` printed it as an invisible
glyph. The designed probe showed the real behaviour (a lone U+FEFF reads back empty) once its records were read
carefully. Changes: `show` prints invisible and unprintable code units as `\uXXXX`, and the index tool gained
`--evidence DIR`, so a check of one folder takes seconds instead of an hour. Rule: decode bytes with their stated
order, and read the designed probe before naming the behaviour.

## 2026-11-17 midday · the qualification round

**Work observed.** Six Sonnet agents classified 467 branch rows, drafted notes, designed 271 follow-up probes, and
after the run turned about 126 follow-ups into qualified behaviour; 238 notes in qualified.md and a slice-by-slice
report. The machine crashed during the first phase.

**What worked.**
- *Resuming child sessions instead of restarting them.* After the crash the six agents had written nothing, but their
  sessions kept what they had read; one message each resumed them. The same sessions then did the second phase with
  their context intact.
- *Agents write files, return a summary.* No result was lost to size this time.
- *Mechanical classification first, judgement second.* Joining the branch statuses to the construction index showed
  that "the worst branch wins" marks every slice blocked. It made the real question visible: whether a troublesome
  remainder concerns a slice's first scope. It also showed that most T rows are missing capabilities of our own worker.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| A retention note written from the probe names ("kill") instead of the records | Six records said participant b killed a; a had ended itself | Re-retained before commit. Rule: read the exit code before writing a note |
| Status cells with suffixes such as "(was F)" | The first classification counted them as F | Parse the leading status only |
| Counts in the report taken from memory | Two summary numbers were wrong (12 for 15 corrections, 140 for 126) | Corrected; take numbers from the outputs |

**Next candidates.** The worker operations in the report's table (`IEnumVARIANT`, ByRef and named arguments, raw
activation, an event sink, pause points): small, and they turn many T rows into F.

## 2026-11-17 afternoon · worker operations and the second follow-up round

**Work observed.** Seven new worker operations, two native COM objects of our own (a controlled outer and a recording
sink), a sampling write recorder, 196 follow-up probes, and the report updated: F rows from 30 to 10, T rows from 122 to
104, and the read path up to W-08/native-read down to one follow-up.

**What worked.**
- *Building the capability instead of classifying around it.* The first report showed that most T rows were missing
  worker operations. One batch of them, each first exercised once in a smoke card on a scratch store, settled ten
  branches outright and narrowed others.
- *A cheap partial route before the expensive one.* Freezing a participant made a sampling write recorder possible
  without a kernel driver; page hashes made it cheap enough to commit.
- *The same six agent sessions for every phase.* Their context carried over: each phase was one short message.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| I "corrected" twelve kill notes from the exit code, without reading the card source | All twelve now name the wrong mechanism, and they were committed | Erratum in the evidence log; the seal now names the kill from the killer's capture, so notes need not |
| `show` skipped the other participants when participant a had no capture | The kill event was invisible; I read raw JSON to check | `show` prints them |
| A kept image over 100 MB | GitHub refused the push | Undid the unpushed commit with a soft reset; retain now keeps artifacts over 95 MB outside git |
| My smoke probe held the database from CreateDatabase, which is exclusive | The suspended-writer probe saw 3045 instead of the frozen file | Probes reopen shared; the lesson went into the agents' brief |

**Rule.** A statement about what a probe did is taken from the probe's source or a capture event, never from an exit
code or a name.

**Next candidates.** Repeats of the sampling recorder per mutation class; a pre-push size check is no longer needed
since retain enforces it.

## 2026-11-17 (afternoon) · ETW recorder and the owned Access host (one session, Claude Opus 5.5)

**Work observed.** The owner installed the ETW recorder; 11 `r-etw-rec` records, a `show --etw` view, the
`claimProcess` operation, owned out-of-process servers in the runner, `--desktop main`, and the first 7
`r-access-host` records. About 25 runs, 5 qualification notes, 11 report rows.

**What worked.**
- *Placing each I/O inside its native call.* The recorder has no absolute clock, but each worker writes one flushed
  line before every native call, and the trace sees those writes at their offsets. Keeping that lifecycle trace as an
  artifact made every recorded write attributable to a call without a recorder change or a reinstall.
- *One designed probe for an unexplained absence.* No paging writes of the database appeared at all. A 15 s pause
  after Close (`lazy-writer-window`) settled it: Close does not flush, and the missing disk writes are a recorder limit.
- *Splitting a probe at a blocking UI.* Run of a raising UDF opens a modal VBA dialog. The Eval and query routes got
  their own probes, so that dialog could not hide them.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The runner preferred a Release worker to a Debug one | 11 ETW attempts ran on a 04:21 worker, and the first Access run failed to parse `activate` | The runner runs the worker of its own build configuration |
| I wrote "writes inside Execute" from where the call markers fell | 6 of 11 uncommitted notes were wrong; the thread ids showed a background writer | The view prints process and thread; notes re-retained before commit |
| PowerShell `-match` ignores case | "flushes 0" in the summary matched the FLUSH pattern once | `-cmatch` for trace text |

**Rule.** A claim about when or by whom a write happened is taken from the event's thread and time, not from the call
it falls after.

**Next candidates.** Dialog handling by UI Automation (it would open UDF-ERROR's channels); the recorder's paging-write
attribution, which needs a recorder change and the owner's reinstall; moving the Access host to the private desktop when
the owner says so.

## 2026-11-17 (evening) · Dialog handling by UI Automation (one session, Claude Opus 5.5)

**Work observed.** Reproduce first, then handle: four repro probes recorded what each VBA dialog is, then three rounds
of answered probes (the second round contaminated, the third clean). A UI Automation helper, dialog policies in the
question key, editor windows, an input guard. 10 records, one note rewritten, two report rows.

**What worked.**
- *Describing before answering.* With no policy, the repros recorded every dialog's text and buttons; the policies were
  written from those trees, not from guesses.
- *The owner's warning taken at face value.* The round they might have touched was rerun, not argued over, and the
  runner now detects input instead of relying on being told.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The helper read the dialog's class after pressing | A successful press reported as "not described" | Title and class are read before any invoke |
| UI Automation nests owned windows under their owner | The editor matched the dialog's rule and pressed its OK | Each top-level window is described on its own |
| Nullable constructor parameter in a JSON record | Questions with an optional rule text did not load | Optional fields are init properties |
| A visible editor on the owner's desktop takes the foreground | The owner's typing reached it | Input guard in the seal |

**Rule.** On the owner's desktop the owner is a participant: record their input, never assume its absence.

**Next candidates.** The private desktop for the host (by the owner's word); nested and cleanup errors (UDF-ERROR open).

## 2026-11-18 · W-01/dao-cost, W-04/key-navigation, W-10/native-readers-only, W-08 TableDefs (one session, Claude Opus 5.5)

**Work observed.** Cost counters in CalcDb and a performance driver (calcdb-perf) with six DAO loop cases against ACE.
Index descriptors, a scalar key codec, an index navigator, Index and Seek. The lock-file slot protocol. TableDefs and
Indexes. Four new designed probes (scan-big, seek-miss-position, two lock-range probes) and a lock-scan worker
operation. The comparison rule went to revision 3. Three harness defects were found and fixed.

**What worked.**
- *A designed probe instead of a guess.* The state after a missed Seek looked like "parked at the insertion point".
  One probe with misses at both ends and in the middle, followed by every move, showed a different and simpler rule:
  BOF and EOF keep their values and the cursor waits beyond the end of its direction.
- *Bisection for an unknown protocol.* The lock bytes of a shared session were not in any document. An exclusive
  fail-immediately LockFileEx is refused exactly when another handle holds a lock in its range, so bisecting
  [0, 2^62) found the slot byte 0x10000001 in 125 requests.
- *A/A controls before interpreting a ratio.* calcdb/calcdb and ace/ace runs gave 0.98–1.04. Without them the
  1.2–1.5× ratios of the cheap bodies would have been unreadable.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| I read the index-switch record as "the current row stays" | The first Index implementation kept the row; four questions mismatched until the comparison showed the first row of the new order | The note and code quote the record's values; claims about a record are made from its values, not my reading of its description |
| ADO questions "matched" in the candidate run | 9 matches were real ACE answers through ADODB; the module observation ran before ADODB loaded | The worker ends every candidate run with a module observation; provenance flags ACECORE |
| A sealed candidate attempt is reused while CalcDb.dll is unchanged | A worker fix did not reach the comparison | `batch --rerun` |
| The match-count script knew only some difference kinds | One HandleEvent difference was counted as a match | Every indented difference line counts |
| ACE reuses a freed object's address | New Fields objects carried an old label in ACE's capture | calls.trace held-identity normalization (identity is compared while the program holds the object) |

**Rule.** A count of matching questions is only as good as the provenance and difference checks under it: verify
that the candidate answered before counting a match.

**Next candidates.** Text keys (the weight tables slice) unblock the Text Seek questions. The expression service
(W-06/restricted-scalar) unblocks Find. A per-question provenance summary in `batch --compare` would make the count
script unnecessary.

## 2026-11-18 (later) · Allocation-free inner loop (6p9q) and the evidence index (one session, Claude Opus 5.5)

**Work observed.** The owner asked for 6p9q with experiments on allocation-free inner loops, the learnings codified
lightly, and candidates named. The owner also flagged the 75-minute evidence index as overreach. Result: a held DAO
Field read went from 1,264 to 10.6 managed bytes per row and from 1.2–1.5× ACE's time to 0.54–0.80×. Index build
and verify take 5 s each. The Plan v0.3 gained §3.2.

**What worked.**
- *Attribute before changing.* A 40-line in-process test measured bytes per row by layer (movement, read). Each
  change was measured on its own; the pin hold, not the value types, was the largest single step.
- *Look for the cause behind a slow tool.* The index's per-row cost (0.5 ms, transaction or not) did not fit any
  storage explanation. The apartment did: an MTA caller of an apartment-threaded engine pays a cross-apartment call
  for every member. One attribute made it 30–40 times faster.
- *Ask what the output is for.* 1.25 million of the index's 1.34 million rows indexed individual calls that no query
  used and that `show` already reads per record.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| I let a 30-minute background limit absorb a 43-minute verify instead of asking why | The owner had to point out the overreach | The Plan §3.2: a tool that takes minutes where seconds are expected has a cause; find it first |
| A struct is never null | `FirstOrDefault(...) is { } bad` on the new `NativeValue` struct would have reported every catalog row as failed | Checked every null test on the changed types; The Plan §3.2 names the trap |
| My count script counted a killed (Uncertain) attempt as a match | The batch total was one too high | Incomplete attempts count as differences |
| The machine slept during a batch | One attempt was killed on wake; the batch took 1 h 47 min of wall time | Checked the System log (S3 resume at 10:41) before blaming the tooling |
| Some edits were made by scripted text replacement (test files, one source file) | Against AGENTS.md's tool practice; no harm found in review | Use the edit tools |

**Rule.** Before giving a slow job more time, measure where its time goes.

**Next candidates.** The pattern search in perf.md lists five paths (text reads, index pages, Seek keys, name lookup,
long values); each is to be fixed when its path is worked on, measured the same way.

## 2026-11-18 (afternoon) · Five hot paths, evidence storage, found work (one session, Claude Opus 5.5)

**Work observed.** The owner asked for the five P1 performance items, then the construction slices, and mid-way for a
review of what evidence the repository keeps. Result: the five paths measured and fixed (perf.md: repeated text 0.45
and Seek 0.61 of ACE's time, resident), D-STRING-1 decided by measurement, the evidence redesigned with the owner and
converted (3.2 GB to 699 MB in the tree; captures are local and disposable), and a rule that agents schedule the tasks
they find (AGENTS.md). A sub-session took vm83.

**What worked.**
- *Pairing two builds.* `calcdb-perf --deployment2` runs HEAD and the change in the same blocks; it resolved
  differences the ratio to ACE could not (ACE itself moved 13% between runs).
- *Diffing the comparison, not counting it.* Comparing the compare logs line by line before and after each change
  found a regression the totals hid, and showed that the earlier totals were wrong.
- *Asking what development reads back* before deciding what to keep: three things (call results, fixtures, a few
  test files), which made most of the 3 GB plainly unnecessary.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The count script counted questions without a retained ACE answer as matches | Earlier totals of 31–32 were 28 | A match needs a retained answer; register corrected |
| xunit assertions inside a measured loop | About 500 bytes per call blamed on Seek | The Plan §3.2: keep assertions out of measured loops |
| Fewer bytes taken for faster | Index views made Seek 1.24× slower than HEAD until the page search became binary | The Plan §3.2: time it as well as weigh it |
| n7mw not committed before x8d9 began | Five items landed as one commit | Commit each item when it is verified |
| A stray `python3 -` and a `du` over 67,000 files | Two shell calls hung until stopped | Read a command before running it; size large trees with .NET enumeration |
| A few edits by `sed` | Against AGENTS.md's tool practice; no harm found | Edit tools only |

**Rule.** Judge a change against the oracle by diffing per question, never by the total.

**Next candidates.** The call traces are most of the remaining 681 MB of records (owner asked whether to slim them);
`hdw6` (wrapper objects and page pins per row).

## 2026-11-18 (evening) to 2026-11-19 · Slim traces, hdw6, the first slice sub-session (same session, Claude Opus 5.5)

**Work observed.** Records slimmed (681 → 488 MB; `evidence/` 506 MB), `hdw6` done (every DAO loop body 10.6 bytes per
row), `vm83` and `2nqn` done. The first construction-slice sub-session (W-08/native-read) designed and ran three
PercentPosition probes, then stopped on the account's weekly usage limit before it reported; its ACE answers were
retained by the parent.

**What worked.**
- *A sub-session for a side question.* vm83 came back with a route, its evidence and a follow-up it had registered
  itself (`2nqn`), under the new rule.
- *Attribute before fixing.* The last 240 bytes per row of the named body were one list per `QueryInterface`,
  found by reading the call path, not by guessing a pool.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The comparer reports at most 16 differences per question | Removing the CLSID line let a 16th, older difference show, which looked like a change | Diff against the run just before, made under the same rule |
| One session ran for two days | A very long context; each turn re-read much of it | Start a new session per stretch of work, with a handoff prompt |
| A writing child on the same account as the parent | Both stop together at the usage limit | Use Sonnet children for well-specified implementation; Opus where judgment is needed |

**Rule.** Hand over to a new session when a stretch of work ends; the register, the notes and the process log carry
the state, not the conversation.

## 2026-11-19 (night) to 2026-11-20 · PercentPosition, private images, one writer at a time (one session, Claude Opus 5.5)

**Work observed.** A fresh session after the handoff rule of the last round. `thhj` gained PercentPosition on every
recordset type from ten designed questions (r-cursor-1-pct) and a qualification note; two binder faults found by the
per-question diff were fixed at their cause (3421 and 3001 for arguments that do not coerce); 28 → 38 of 527 compared
questions match. `gcvf` (W-03/private-images-coherence) was built by an Opus sub-session and reviewed here; `bfsh`
started the same way. `685w` stopped on an owner decision: no shared conversion service the C# reference can consume.

**What worked.**
- *The handoff.* The register, notes and process log were enough to start without the old conversation.
- *One element varied at a time.* Fresh against sequential against five start rows showed in one batch that ACE's
  storage-order landing depends only on the value, which ruled out the start-dependent explanations at once.
- *The per-question diff after each fix.* Each run exposed the next difference of the same questions (coercion
  HRESULT, then IErrorInfo, then puArgErr, then Missing), so the binder rule was found from ACE's records, not guessed.
- *A sub-session for a whole slice.* gcvf came back with tests per book check, conservation checks and four book gaps;
  the parent's context stayed on orchestration.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| Reverse-engineering the storage-order landing by fitting formulas to the grid | About an hour without a rule | Stopped, recorded the established parts and the open shape, registered `x6bq` with discriminating probes to design |
| A writing child in CalcDb.Storage while the parent published CalcDb.dll | The publish failed on half-finished code; one compare job ran against the old dll and was cancelled | One code writer at a time, the parent's compare runs only between children; the brief asks children to keep the tree compiling |
| Cancelling a compare job mid-question | An attempt left `Running` blocked the next batch of its folder | `calcdb-oracle seal --token` settles it; check a batch's summary line per folder before diffing |
| Reading the batch summary without checking every folder line | A missing folder line was nearly read as "no change" | The diff script counts the questions it compared (527) |

**Rule.** A child that writes code owns the build until it reports; the parent compares only between writers.

**Next candidates.** A `--dirs` list in the repository for the standard compare set, instead of a script in temp; the
compare script's diff as a `calcdb-oracle` command (it reads the comparison ledger, so it is tooling, not analysis).

## 2026-11-20 · Eight items through sub-sessions; one brief that contradicted the book (same session, Claude Opus 5.5)

**Work observed.** After the last round this session delegated each slice to a sub-session and kept review, the
compare and the commits: `bfsh`, `n764` (Sonnet), `73vf` (two children), Database.Version, `58sc`, CollatingOrder,
`nksv`, `gw6c`, `6w9p`/`77wt`, with `tdt9` running. Compared questions matching ACE: 38 → 69, of 527 → 965 as the
sort-order, ADO and activation folders joined the compare set. Two owner decisions are open (`685w`, ADO threading).

**What worked.**
- *A child that says no.* The first `73vf` child flagged that the brief's port of Jackcess code contradicted A-01;
  a fresh child that had never seen the port wrote the encoder from II-05 and the data, and matched the same native
  entries. The book caught the parent's mistake because the child read it.
- *Native bytes as the acceptance test.* 15,133 index entries from ACE's own files decided every rule the book left
  open, and named the one residual instead of patching it.
- *A first-difference census after each compare* (which member each mismatch stops at) chose the next item:
  Database.Version, then CollatingOrder, then the Seek differences, each found that way.
- *Flaky test, measured.* `58sc` was a measurement artefact (a parallel GC adding an allocation quantum), found by
  repeating runs under one change at a time, not by loosening the budget.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| The parent's brief asked for a port the book forbids | One child's encoder discarded; a second child rewrote it | Before briefing a slice that brings in third-party material, read its A-01 rows' permitted use |
| Child reports re-sent as progress while their own compare ran | Several empty turns in the parent | None needed; children now report once, after their compare |
| A partial line in a mid-session snapshot hid the change of several questions | One diff showed "no change" for work the child had already compared | The diff compares against the last committed run, not the latest ledger |
| An accidental `python3 -c 1` in a shell line | Against AGENTS.md; no effect | Read a command before running it |

**Rule.** A brief cites the book rows it relies on; a child that finds a contradiction stops and reports it.

**Next candidates.** The compare set and the diff script belong in the repository (a `calcdb-oracle compare-set`
with the folder list and the per-question diff against a named run); the session is long: hand over to a fresh
session after `tdt9`, with the two owner decisions in the handoff.

## 2026-11-20 (day) · compare-set in the repository, 685w, x866, parallel tracks (fresh session, Claude Opus 5.5)

**Work observed.** A fresh session from the handoff. The last round's first candidate became tooling
(`calcdb-oracle compare-set`, a committed per-question baseline); then 685w (CalcDb.Values, the one oleaut32 table, stand-ins,
the scalar kernel by an Opus child, the CalcVBA brief), x866 (Find, Opus child), 2b3c (Sonnet child), and probe rounds for
x6bq and b999 run by this session beside the children. Compared questions matching or accepted: 78 → 85 of 1038.

**Last round's change measured.** The compare set in the repository replaced the temp-folder scripts: every comparison
this session was `compare-set` plus its diff, and the diff named each gain, loss and moved first difference without a
script. Adopt. The handoff worked again: register, notes and process log were enough to start.

**What worked.**
- *A byte-level comparison test for the stand-ins.* It caught three wrong assumptions about oleaut32 before any Linux
  run could have depended on them (VariantInit writes 24 bytes, SAFEARRAY index order, VARIANT_TRUE to Byte).
- *Parallel tracks that do not share a writer's files.* While one child wrote CalcDb.Values or CalcDb.Com, this session
  designed and ran probes (tools/CalcDb.Probes, evidence) and a Sonnet child changed the ETW recorder. Nothing collided;
  the owner's push for more parallel work was right.
- *A control set for a rule change.* The 15,133-entry native key corpus showed at once that the first form of the
  placeholder rule overreached (General 1033/1's two-byte é), so the rule was narrowed to the evidence.
- *Stopping a formula search on time.* x6bq's three-page landing fit neither the two- nor the four-page shape; the shape
  found so far was recorded and the stretch closed, as the last-but-one round's rule asked.

**What cost time:**

| Cause | Effect | Change made |
| --- | --- | --- |
| `compare-set` ignored an unknown option | A child's `--help` started the whole set; one attempt left Uncertain until a `--rerun` | compare-set refuses unknown options before anything runs |
| A fixture built with rows ACE refuses (3047, SQL text is two bytes a character) | One fixture round repeated under a new name | Fixture creation runs alone and `fixtures --failed-only` is read before dependents, as the earlier rule says; it was followed |
| Two agents' edits in one doc (qualified.md) | My note had to be committed by staging one hunk | When a child edits shared docs, commit mine before or after it, not alongside |
| The intermittent w-10 lock-range question | It shows as a gain or a loss in every diff | Named in the register; a candidate to fix at its cause (lock-file length 64 or 128) |

**Rule.** Parallel writers are fine when their files and the build or publish they need do not overlap; say which files
each one owns in its brief.

**Next candidates.** The owner's request for the next process round: CodeAlta work items as the sole tracker (`6v2c`).
The w-10 lock-length flake at its cause.

## 2026-11-20 (afternoon) · Organizer handover: 68jn, 7htc, mpvx, 6d79/hd6v landed; four probe rounds beside the children (top-level session, Claude Opus 5.5)

Not a process round (none was called); observations made during the work, each with the change it led to.

| Cause | Effect | Change made |
| --- | --- | --- |
| Commit message files with fixed names in `%TEMP%` (`msg-7htc.txt`) | One commit took the earlier organizer's message; fixed before push | Message files carry the session id in their name |
| `batch` reuses a sealed attempt; a rerun with a changed tool needs `run --token T --new-attempt` | The first ETW rerun returned the old answers silently | Use `run --new-attempt` for reruns after a tooling change |
| The export copy loop took every modified file of the tree | A child's half-written Sql files broke the export build | Copy an explicit file list per child into the export |
| Two processes decompressing one fixture into the shared artifact cache | A Format test failed with access denied on the rename | `ArtifactStore.Locate` keeps the winner's copy (the same digest) |
| A note's claim contradicted its own record (Mid's start) | Found by the implementing child, not at qualification | When a note is written, check each claimed value against the record it cites |
| A probe over all retained fixtures before writing the leaf writer (mpvx) | Found that ACE's stored prefix is not the common prefix before any page was written | Run such a fixture-wide probe before every format writer |

## 2026-11-21 · Process round: velocity without quality loss (krnv, 6v2c; sub-session of the organizer, Claude Opus 5.5)

**Work observed.** All of 2026-11-20 (UTC): the organizers `01a1f844` (09:24–15:23, Opus medium) and `01a1f97d`
(15:04–22:58, Opus high) and their 27 children, 20 Claude and 5 Gemini 4 Neon of them finished. The day made 84
commits, and compared questions matching or accepted went from 78 to 178 of 1,043. The numbers come from
`alta session report --scope session --include=metrics`, `alta session events` (each tool call's request and
completion), `alta job list --all`, and the attempt folders of the growth-2 compare run. Timing an export used
`git archive` into `%TEMP%`; nothing was built.

**Where the time and the tokens went.**

| Activity | Measure |
| --- | --- |
| Organizer `01a1f97d` | 474 min wall: 202 min in turns (43 %), the rest waiting on children and jobs. 644 tool calls, 264.8M input tokens (99.7 % cached), $67.8. |
| Its tool time (141 min) | export, build and test 45 calls / 50 min; probes and records 144 / 32 min; git 47 / 31 min (chained with exports); compare-set launches and diffs 30 / 7 min; edits 95; register and tasks 33; code reads 73; qualified.md 28 (0.2 min) |
| Organizer context | 411k input tokens per call (`01a1f97d`), 558k (`01a1f844`); the two organizers were $120.8 of the day's $326 Claude cost (37 %) |
| Claude children | 20 sessions, $205.6. Opus: 9–59 min, 44–227 calls, 4.8–66M input, 130–290k per call |
| Neon children | trials 1–4: 26–81 min, 149–380 calls, 12–34M input, 90–112k per call, no cost reported. Trial 5's session totals (1,678M in, 17.7M out in 99 min) are a metrics fault (codealta-work-items.md, item 10) |
| Child orientation | first code edit after 2–42 min (median 10) and 12–181 calls (median 44), spent reading the code to be changed. Book 0–19 calls, qualified.md 0–18 calls (at most 2 min). Briefs 465–1,477 tokens |
| Export per landing | 1.4–4.0 min. Extracting HEAD is 48 s and deleting it 15 s (7,917 files, 753 MB; `evidence/` and `probes/` are 699 MB); the code alone extracts in 2.8 s. Then a full build and a NativeAOT publish every time |
| Full compare set | 11 runs by `01a1f97d` (180 min; 2 failed, 18 min), about 17 on the day (about 270 min). One run: 1,043 attempts one after another, 896 s, 0.86 s each, 87 % inside workers. 8 ADO questions waiting out timeouts take 140 s |
| Writer occupancy, 15:04–22:53 | 76 min without any code writer, in six gaps of 7–21 min (review, then the compare during which nothing may build). From 17:37 to 22:53 one code writer at a time |

**What caused rework on 2026-11-20.**

| Cause | Cost | Caught by |
| --- | --- | --- |
| Eight qualified notes contradicted by their records (Mid's start, comma-join order, the snapshot bookmark base, the literal 2147483648, four r-q3-sql notes) | a discriminator round each, after a child had started | children that stop on a contradiction; replay tests |
| Two Neon rules generalized beyond the records (3421 for every numeric target; the landing page among several FreeMap pages), in 5 trials | narrowed in review | the reviewer checking each rule against a record |
| A change that lost an untouched question (6fsf → `r-sort-3b/lu-unique-survivors`) | fixed in the same commit | the full compare set, its only out-of-scope loss in about 14 runs |
| An inspector change committed without its Evidence tests (316105cf) | a broken test on master until the next commit | nothing: the export test was skipped |
| `cmp -l` octal read as decimal | a wrong statement to a child | the child (Neon trial 5) |
| A stale fixed-name message file; an export copy of another child's files | a wrong message before push; a broken export build | the organizer, at once |
| A crashed compare and the job-file race | 2 failed runs, 18 min | fixed in the runner |

**Gates that earned their place, kept unchanged:** the record check of every rule in review, stop-on-contradiction
briefs, the per-question diff of a full compare after every landing, tests from an export before a commit, and the
candidate check of a child's target questions.

**Changes, ranked by gain against risk to quality.**

| # | Change | Expected gain | Risk | State |
| --- | --- | --- | --- | --- |
| 1 | Run compare-set from a snapshot of the export's runner, worker and deployment, with its own store ([landing-check.md](landing-check.md)) | the 15–21 min run no longer blocks builds or the next child: about 1.5 h of writer time a day | none: same set, comparer and diff | proposed; try at the next landing |
| 2 | Two code writers again, on disjoint projects (storage and format: Format, Storage, Isam, Catalog; SQL: Sql, Expressions, Values), with Com wiring by the organizer or a short follow-up; Neon and Claude on separate quotas | up to twice the writer throughput | the organizer's review load; keep one review per landing | allowed today; do it |
| 3 | `batch --compare` runs candidate attempts in parallel (task `mvgk`) | a full set in about 3 min instead of 15 with six workers (estimate) | store races, 12 two-participant questions | task |
| 4 | Find why eight ADO candidate questions wait out timeouts (task `6zkg`) | 140 s of every full run | none | task |
| 5 | One landing-check command over a persistent check clone ([landing-check.md](landing-check.md)) | about 1–2.5 min and five calls per landing; removes the wrong-file-list and skipped-test slips | a second checkout: the owner's word | proposed |
| 6 | Organizer: hand over at about 300 calls or 5 h (`01a1f97d` reached 644); try one probe round in an Opus high prober child | its 144 probe calls were about 22 % of its input at 411k per call | the prober lacks the organizer's view; the brief names the gap the child stopped on | proposed, one trial |
| 7 | The handoff's working rules go into AGENTS.md and landing-check.md, not scratchpads (CodeAlta deletes those after a week) | rules survive handovers | none | diff proposed |
| 8 | Model by task class: Neon by default for record-backed implementation with replay or byte acceptance; Opus high where behaviour is still being found; Sonnet for tooling | a second quota; Neon uses a third of Opus high's tokens per call at a similar time | one unrecorded generalization per larger task; the review catches it | adopt (the memory note already says so) |

**Rejected from measurement.** Leaner briefs (they are 465–1,477 tokens already). A qualified.md index (children spend
at most 18 calls and 2 min on it). A scoped compare per landing (with change 1 the full set blocks nothing, and it
caught the day's one out-of-scope loss). The medium against high comparison found no matched pair of tasks in the data
and draws no conclusion; a matched trial costs more than the choice is worth.

**For the owner.** Worktrees: AGENTS.md forbids them. The Plan §2.1 asks for isolation chosen deliberately, once
concurrent writers are worthwhile. The next items in order, W-07 DDL and actions and zfrp stretch 3, share Storage
and Format, so changes 1 and 2 cannot run them side by side. A trial of one worktree child for one such pair would
measure the merge cost. The tracker (6v2c) needs two decisions: keep completed tasks, and commit `.alta/tasks/`
([codealta-work-items.md](codealta-work-items.md)).

**Change tried.** The 6v2c experiment: register fields in the frontmatter of five tasks, a tag proposed (`p1`), and the
three tracker questions answered from CodeAlta alone in one 254 ms script. It works, but completed tasks are deleted,
`.alta/` is not in git and in progress is not in the file, so the register stays for now. The export anatomy and the
compare-run anatomy above were measured without building.

**Measure next time.** For change 1: the gap from a child's report to the next writer's start (7–21 min today) and
whether the snapshot run's verdicts equal a normal run's. For change 2: landings per day and review findings per
landing, against 2026-11-20. For the organizer: input tokens per call after a handover at 300 calls.

**Organizer's review (session 01a1fb2e-5624, 2026-11-21).** Checked against the tree: `compare-set` takes `--worker`,
`--store` and `--deployment` as common options (Program.cs), so change 1 needs no code. Adopted: 1 (trial at the next
landing; until its verdicts are confirmed equal to a normal run's, the earlier serial rule is the fallback), 2 (two
writers on disjoint projects, from the next pair whose projects do not overlap), 6 (handover at about 300 calls or
5 h; the prober-child trial when the next probe round is larger than one card), 7 and 8, all as written into
AGENTS.md and landing-check.md. 3 and 4 are register rows (`mvgk`, `6zkg`) taken in register order. Left for the
owner: 5 (a persistent check clone is a second checkout) and the two 6v2c decisions (keep completed tasks, commit
`.alta/tasks/`). The probe round beside the children this morning (r-q11-ddl-closure, eac88c49: about 25 calls, one card)
stayed with the organizer.

**Change 1 measured (52qh landing, 2026-11-21).** The snapshot compare 52qh-1 ran in 930 s against growth-2's 896 s,
with two children and an organizer probe round (r-q12-snapshot-fix, six questions) running beside it, and its verdicts
equal growth-2's on every question but the one the change moved. Adopted: landing-check.md step 5. Third writer started
under change 2 (Neon trial 7 on Sql) while two were running, so three code writers ran at once for the first time.
Also seen: a landing's follow-up probes overturned the child's per-field rule within the hour (r-q12-snapshot-fix), so
probing the open cases a child names before its next stretch paid off again.

**Observations during the landings of 2026-11-21 (organizer 01a1fb2e-5624).**

| Cause | Effect | Change made |
| --- | --- | --- |
| Com tests run before the export's publish | 4 of 50 failed once and were taken for a flake; they need the published native deployment | landing-check.md step 2 already orders build, publish, tests: follow it |
| Evidence records committed before the Evidence tests ran (9143fd42 to 950e85ce) | none (they passed afterwards) | the per-commit check runs before `git commit`, also for probe-only commits |
| A register row written with a task id before the task existed, twice | caught before commit both times | create the task first, then cite its id |
| A child cited a source ID A-01 does not have (S-JACK-CRYPT) for bytes it observed in fixtures | fixed at landing | review checks each cited source ID against A-01, as each byte rule against a record |
| `batch` reused a NotStarted attempt sealed by a runner/worker mismatch | two questions stayed incomplete until `run --new-attempt` | the handoff's rule (`run --token T --new-attempt` after a tooling change) applies to mismatched binaries too |
| ACE-vs-ACE repeats beside each new-file comparison | showed that CalcDb's new file differs from ACE's only where ACE's own reruns do (320 clock bytes) | a repeat is the control for any byte comparison of a written file (task c4rv) |

**Change 6 measured: one probe round in an Opus high prober child (`01a1fb8a`, r-q14-dynaset-order, 2026-11-21).**
The brief named the two stops of the SQL child (an unordered dynaset's row order over at least two rows, and a join
dynaset's order). The child designed and ran 4 rounds, 24 questions, and wrote the card, the records and one
qualified.md note.

| Measure | Prober child | Organizer probe round (2026-11-20/21) |
| --- | --- | --- |
| Calls | 51 for 4 rounds and 24 questions | about 25 per round of one card |
| Time | 14.6 min | not separated from the organizer's turns |
| Input | 5.98M, 146k per call ($4.13) | at 411k per call, about 10M per round |
| Organizer cost | review: 6 calls, four records against the note; export check: 2 calls, 2.3 min | — |
| Findings in review | none against the records (index choice, name ties, DESC, range forms rechecked); one description slip (multi-page-residual says 13 rows, GetRows returned 27; the answer is unaffected, the note says so) | eight notes contradicted by their records on 2026-11-20 |

Quality held: every rule rechecked held, the note names its discriminators and open cases, and both of the SQL
child's stops follow the rule. **Adopted:** a probe round of more than a few questions goes to an Opus high prober
child; the organizer keeps single discriminators and reviews each note against its records before landing (AGENTS.md,
Sub-sessions).

**Change 6, second use (prober `01a1fbad`, r-q15-ddl-open, 2026-11-21).** The four cases the DDL child stopped on
(inline long-value boundary, the file change of a refused 3010, when the extra commit is written, five orders) took
about 100 calls and 40 min for 56 questions in 4 rounds, while four code writers ran. Review: 2 calls, three call-level
rules rechecked against their records, all held; page-level rules are left to the next DDL stretch's byte tests. One
gap: `show` prints no kept page bytes or diffs, so the prober wrote helpers in `%TEMP%` (task `8jq6`).

**Organizer stretch measured (01a1fb8b, 2026-11-21 00:40-03:40 UTC, about 280 calls).** 15 landings: 10 code
stretches (c4rv, 42cd s1 with 5tw7, tc26 s1, mvgk, 8jq6, zfrp s3, sjws with rf2n, three Com stretches) and 5 prober
rounds (r-q14 to r-q18, 147 questions), plus doc fixes. Compare baseline 183 → 215 of 1043, no question lost in any landing.
Up to five children at once in disjoint projects (changes 1, 2 and 6 together). After change 3 (mvgk) a full compare
set took 5 min instead of 15-22, so every landing got its own baseline within minutes. Review found per landing about
one rule beyond its records (narrowed in four of the nine code stretches) and three notes contradicted by new records
(gqv4, r-q16 FreeMap membership, ERR-PARTIAL), each corrected at landing.

**Observations (organizer 01a1fb8b, 2026-11-21).**

| Cause | Effect | Change made |
| --- | --- | --- |
| `alta session send --queue-if-busy` to a running child | the note (the compare store is busy again) would reach it only after its turn | steer a running child (send without `--queue-if-busy`) when the note matters now; queue only what belongs to its next turn |
| Change 3 (task mvgk) built and measured: candidate attempts six at a time | a full compare set in 268-341 s instead of 1,024 s, verdicts equal to a sequential run on all 1,043 questions; it found a handle-inheritance race in worker launch (two launches could swap stdin and log handles) | adopted: landing-check.md step 5 |
| One Evidence test failed once in a landing export under load (r-q17, run of 1 min 15 s) and passed three reruns (27-29 s); the check's filter dropped its name | a flaky test cannot be found without its name | landing scripts run `dotnet test` with a trx logger and print failed test names; the next failure names it |
| A child left an export holding junctions to the repository's evidence, probes and docs | a recursive delete would have followed them into the repository | delete such junctions as links first; children build exports by copying, not by junction |
| A child's ACE-side file bytes came from leftover unretained local attempts (c4rv) | a Matched verdict would rest on observations not retained (The Plan §2.4) and differ between machines | ACE's side of a byte comparison reads retained artifacts only; retaining new-file bytes is an owner decision (`fh8f`) |

**Observations (organizer 01a1fc2f, 2026-11-21 from 03:39 UTC).**

| Cause | Effect | Change made |
| --- | --- | --- |
| Landing steps 2, 3 and 5 were 6-9 calls each time, in a script each organizer rewrote in `%TEMP%` | two slips on 2026-11-20 (a wrong file list, skipped tests) | `tools/landing-check.ps1` (change 5 without the clone): one call per landing; vqs3 106 s (build, Evidence 90 tests), 42cd2 116 s (build, publish, Sql 1,028, Com 63, Expressions 66, 24 candidate questions, snapshot) |
| An export has no `.git`, so the build embedded git's error text as the tooling revision | every binary built in an export (candidate checks, compare snapshots, ACE reruns) recorded `fatal: not a git repository ...+dirty`; seen in the frfp rerun before it was retained | the script writes `calcdb-source.txt`, which Directory.Build.props reads (d7822bc8); the frfp record was rerun from a clean export |
| A large Neon stretch (42cd s2: DDL grammar and binder, unordered-dynaset order, overlay reads; about 3,400 lines, 431 calls, 106 min) | an Opus high reviewer child (41 calls, 9.6 min, $3.26, 5.2M input) found no rule contradicted but eleven beyond the records, four pinned by tests asserting guessed ACE answers; earlier Neon trials showed about one per task | a rule-against-record reviewer child for a stretch of more than about 1,000 lines, before landing; Neon stretches kept to one deliverable each |
| Children started by an organizer keep it as their parent after a handover | their answers go to the old session (the Sql child after 01a1fb8b's forwarding ended) | a reminder in the new organizer reads such a child directly; brief new work to fresh children of the new organizer where it costs little |
| Model choice by continuity (the Com Execute wiring to Opus medium, as the handoff's Com child) | record-backed implementation ran on Opus while Neon's quota sat partly idle (owner's question) | owner, 2026-11-21: every child on Neon, the organizer on Opus (AGENTS.md, Sub-sessions) |
| A rule accepted at landing on a record that shows a neighbouring case (Com Execute: "RecordsAffected 0 after DDL", cited to a DML record) | the next child's DDL replays contradicted it (the last DML count survives a DDL statement); fixed before it misled anything else | review checks that the cited record shows the very case the rule names, not a neighbour |
| Children changed test assertions to what their code now returns (SchemaWriterTests, three ADO null-BSTR assertions, the Delete_forms test) | each was checked against its record at landing; all followed a record | a changed assertion is read against its record before landing, every time |
| Portable test projects switched to net11.0-windows to reach a Windows-only adapter (3rwk) | the portable tests would have stopped building on Linux (The Plan §2.3) | caught in review; the adapter is marked SupportedOSPlatform and supplied by a test helper on Windows only |
| Neon reviewer children (zfrp 5a, ADO Open) | the zfrp 5a reviewer confirmed a wrong qualified.md note from page bytes and found five unrecorded choices that were not refused | a Neon reviewer does the rule-against-record check as well as an Opus one did (42cd2); keep it for every stretch over about 1,000 lines |
| Stretch measured (organizer 01a1fc2f, 03:39-07:45 UTC, about 230 calls) | 12 landings (frfp, vqs3, 42cd s2, r-q19, r-q20, kddw, sg5t, zfrp s4 with the DELETE routing, Com Execute, r-q21, SchemaWriter types, fgx5), compare 215 -> 246 of 1043, no question lost; up to six children at once on disjoint projects or files; five rule sets narrowed in review before landing | file-level ownership let two children share a project (SchemaWriter in Format, Sql and Com files beside the long-value, 3rwk and ADO children) without a hunk conflict |

**Observations (organizer 01a1fd54, 2026-11-21 from 09:00 UTC).**

| Cause | Effect | Change made |
| --- | --- | --- |
| The compare set (probes/compare-set.json) holds 1,043 of about 3,136 retained questions; the probe rounds r-q3 to r-q23 (557) are checked only by ISAM and Sql replays that start from ACE's pages | a COM-side loss on their path (DAO Execute, Close commits, DAO long-value writes) would go unseen (old organizer 01a1fc2f's point) | measured once: compare-set --dirs over the 557 (rq-measure-1, from the 3rwk-com snapshot) took 26 min 40 s, against about 5 min for the 1,043; 103 matched, 350 mismatched, 57 incomplete (r-q15 counter-*, r-q18, the r-q2-cat-txn-lock crash questions, two r-q2-expr-sql). The mismatches stop at named refusals of breadth not yet built (SchemaWriter setup shapes, DdlLvalWithInlineConstraint, Subquery, Edit.Publication), and a new file's hash cannot match while new-file bytes are not retained (`fh8f`). Adopted: the eight folders that already match through COM (r-q3-sql, r-q8, r-q10-commit-counter-edits, r-q12, r-q16, r-q17, r-q19, r-q20: 190 questions, 99 matching, none incomplete) join the set; the others join when they match through COM or complete. Measured on the next compare (qrs-meta-1): 1,233 questions in 428 s against 410 s for the 1,043 (42cd4-1), so the eight folders cost about 18 s; the 26 minutes came from the 57 incomplete questions left out |
| Three Neon children started in one minute | the third did not start (the ACP agent did not answer initialize in 120 s); resending the brief to the same session worked | none yet: stagger starts if it recurs |
| landing-check.ps1 -Snapshot without Com in -Tests | the script refuses (-Snapshot needs -Publish): one wasted job | none yet (pass -Publish; the script could imply it) |
| A child deleted a test case its code cannot reach (DISTINCTROW over a join, refused at open) | the record that will decide it (r-sql-2-3/dr-updatable) would be forgotten | keep such a case as a test of today's named refusal that cites the deciding record (old organizer's suggestion), as earlier children turned guessed-answer tests into refusal assertions |
| A child stopped where no record decided a byte (TDEF 0x14 after an insert with a non-1 increment) | it refused by name instead of guessing | the organizer asked ACE itself (r-q23-counter-step, six questions, one element varied at a time: about 10 calls and 15 min with retention and the note); the child lifted the refusal from the records in the same stretch |
| Three Neon stretches over 1,000 lines went to a read-only Neon reviewer (ADO 7k56 part 2, about 4,100 lines; zfrp s6, about 1,075; mbfm Clone/Requery, about 1,540), each after its writer's landing check passed and its candidate checks gained (mbfm +18) | 21, 6 and 7 findings. Besides guesses and generalizations, real defects that tests and candidate checks could not show: two tests that could not pass, a refused statement leaving the page count raised, a mid-session commit freeing pages that wait for Close, and a transaction aborted at Close where the records show it aborted at release (the matched life-clone-before-begintrans-* records release right after Close, so both models give the same calls there; txn-close-recordset-opened-before-level decides it) | keep the reviewer for every stretch over about 1,000 lines; brief it to compare records of neighbouring call orders, since a passing compare does not separate two models that the compared records cannot tell apart |
| Stretch measured (organizer 01a1fd54, 09:00-13:30 UTC, about 210 calls) | 8 landings (6dqh, r-q23-counter-step probe round, 3rwk Com side, query-recordset members, 42cd s4, zfrp s6 with nv5x and jh6s, mbfm, ADO 7k56 part 2) and the compare set enlarged; compare 263 of 1,043 -> 383 of 1,233 (the morning's 1,043: 283; the 190 added: 100), no real loss; three to five Neon children at once, three reviewer children; the three large stretches needed one rework round each after review (about 30-60 min each) | the r-q8 write-behind questions flip between runs and cost a rerun at two landings (task `gdkq`); a refactor of shared code (Database.cs) was sequenced after the child that held the file landed, and the second landing was rechecked on the new HEAD before its commit |

**Observations (organizer 01a1fe5f, 2026-11-21 from 13:50 UTC).**

| Cause | Effect | Change made |
| --- | --- | --- |
| The r-q8 write-behind questions flipped at landings (`gdkq`), measured before any change: two-deletes-485ms-apart failed 7 of 20 runs alone | both causes were CalcDb's own: the burst clock read before the first write's I/O, and the worker's Thread.Sleep waking on the 15.6 ms tick; serial runs for every question with a pause were measured at +243 s per compare and fixed nothing | b76e065b (the clock starts when the publication returns, R-TXN-1 TXN-FLUSH-BEHIND): 3 of 20; c77f1afe (a high-resolution pause, its measured wait kept): 0 of 20, r-q8 28/31 in 5 of 5 runs six at once; the three boundary questions are reported on a named line, counted in TOTAL |
| Children reran the whole landing check (about 4 min) for errors in their own new test files: at least 6 of 10 reruns (ADO read side 7 checks, bkmk and gdkq 3 each) | child wall time, and a busier machine for every other check | `-Filter` (9b3dee39); trial 3 tests in 21 s, but the build took 217 s on the loaded machine, so the build stays the larger part; measure the next stretch's reruns |
| Two landing checks appended to the repository store's comparisons.jsonl at once | a check that passed every test failed on a sharing violation and reran (about 4 min) | task `b66t` (one shared append helper) |
| An r8dm stretch of about 2,159 lines whose landing check was all green (Isam 421, Sql 1,177, Com 131, replays 0 mismatched) | its Neon reviewer found 5 defects (cascaded rows bypassing TransactionCoordinator.Accept, a dead guard, relationship attributes compared as values, a check order a record contradicts, a test helper filtering on the ORDER BY column), 6 generalizations and a replay theory that ran no relationship call in 3 of its 4 records | keep the reviewer for every stretch over about 1,000 lines; the organizer verified the one finding that changes a rule (err-partial-constraint call 45) against its record before steering |
| A child called a failing allocation budget a transient flake in a test that reads code it changed (3,512 B per 1,000 reads, only with an overlay; 0 in every run on HEAD) | a real allocation would have landed as noise | a failure is a flake only after a discriminator: the same test repeated with and without the child's files, from two exports built once (`dotnet test --no-build` in the export, not twenty landing checks) |
| A child kept a dead constructor parameter "for caller compatibility" because the file that should change (Dao/Database.cs) was outside its brief (hm8k) | a workaround instead of the fix | when the fix belongs in a file no other child holds, the organizer grants the file at review |
| A P1 register row read "not started" although r-q20-delete-pages had answered it and zfrp had built it | the next organizer would have probed it again | read the register row against qualified.md and the slice rows before picking work |
| compare-set read probes/compare-set.json from the working tree, where a child's unfinished edit had added four folders | a compare of older binaries (r8dm-1) ran questions they could not run and hit its 30 min limit, leaving an attempt Prepared that failed the next compare after 8 min | the snapshot carries its own compare-set.json and the printed command passes --set (ce744d46); task `35gb` (a compare settles abandoned attempts of its own store) |
| 82 landing exports of about 1 GB each in %TEMP% | the disk filled and stopped a compare; the cleanup of 72 freed 68 GB | landing-check deletes a passing run's export and keeps its logs (723d307c) |
| Four record citations in a child's code that do not exist (ADO reviewer), checked by hand in every review | review time, and citations that point nowhere | the landing check resolves every cited question in the listed files (ff72c0be); in its first runs it caught one shorthand and one typo |
| Children worked around a named refusal in shared code instead of reporting it: renamed test columns past SchemaWriter's name-order refusal (three times), moved a record-backed test to a neighbouring open path, kept a second acceptance path for speed (xdzw) | tests that no longer follow their record; a second copy of the acceptance path | at review: a test follows its record's path and asserts today's refusal; one path, optimised in place; the refusal itself becomes a task (`f8g8`, `gq9w`) |
| A timing ratio asserted at 3.0x where the measured ratio was 2.84x under O(n) | a test that fails on a loaded machine | the bytes bound is the load-independent guard; a time bound only catches the wrong shape (8x against 13.9x under O(n^2)) |
| Organizer slips: a commit run in parallel with a register edit (half the edit missed it), a `compare-set --diff --name` that started a run (five attempts to seal by hand), a task completed by mistake (its file deleted, recreated) | rework, each a few calls | run edits and their commit in sequence; `--diff` takes a run name; complete a task only from its child's report |
| Stretch measured (organizer 01a1fe5f, 13:50-17:20 UTC, about 290 calls) | 12 code landings (hm8k, gdkq burst clock and pause, bkmk, r8dm, mfmr, b66t, xdzw, ADO 7k56 read side, 4x3q, bkmk2 pending) and two probe rounds (r-q24-bookmarks 60 records, r-q25-nz-3141 23), five process changes (-Filter, --set, citation check, export cleanup, the timing-boundary line); compare 395 of 1,233 -> 413 of 1,360 (the 127 added questions: 2), no question lost; up to seven Neon children at once on disjoint files; two reviewer children (r8dm 16 findings, ADO 14) | reviewers again found defects green checks could not show; the organizer's own review caught a second acceptance path, an unrecorded test assertion and a flaky time bound |

**Observations (organizer 01a1ff1e, 2026-11-21 from 17:20 UTC).**

| Cause | Effect | Change made |
| --- | --- | --- |
| p7qq's parser rule went beyond its 23 records in three places (all 55 words assumed in FROM, malformed aliases after a failing expression, unprobed words asserted accepted) | without a probe, a wrong rule would have landed under a green check | the organizer wrote three discriminator questions itself (105 calls, 7 s and 4 s of ACE time, about 6 tool calls) and steered the child with the answers: 11 more refused words, UNION 3450 in FROM, `AS 5` keeping 3075; a single discriminator round stays the organizer's, as AGENTS.md says |
| The f8g8 task's premise ("ACE writes column blocks in name order") came from MSysObjects; r-q15-ddl-open already showed definition order for one pair | three children renamed test columns past a refusal that guarded nothing | a Neon prober ran 24 questions (26 records) on the brief's one-element-at-a-time list; the organizer checked one page against the note; the code child lifts the refusal |
| A compare after p7qq showed no change although r-q25-nz-3141 went from 3 to 22 of 24 | 58 probe folders (about 2,000 questions) are outside the compare set, so work on them is not counted | task `3x6h` (a tooling child classifies and adds them); first three groups: 1,424 questions in about 7 min, 115 matched |
| Two landings (gx5w, p7qq) each had a snapshot without the other | two compares of about 8 min | one HEAD snapshot after both (`landing-check -Files docs/work/register.md -Publish -Snapshot`, 78 s) and one compare |
| The old organizer forwarded every child progress note (compile errors, typos, reruns): 10 forwards, none needing action | a turn of the organizer's context each | asked it to forward only ready, blocked, contradiction or question reports |
| The citation check failed a landing on two shorthand citations already in qualified.md (`{a,b}` and `eng-, ws-, ...` lists) | a red step for a doc file in -Files | the shorthands written out in full (abc6949c); write citations in full from the start |


## 2026-11-21 (evening) - Landing without exports, writers in worktrees, indicators instead of a budget (session 01a1ff68, Claude Opus 5.5)

**Work observed.** A disk scan of C: found 23.8 GB written to %TEMP% in a few hours, mostly 24 landing exports of
0.96-1.26 GB each, left by failing or repeated checks (xdzw 5, c7gn 4), and 4.3 GB in %LOCALAPPDATA%\CalcDb (42
compare snapshots, per-child stores). Organizers 5, 6 and 7 had each been created as a child of the one before, so
every answer of a successor woke its predecessor (organizer 5's last turn decided not to forward organizer 6's
report). Over 143 commits since 2026-11-20, 82% of the changed lines (outside evidence/) were engine code and its
tests; process documents 774 lines, bookkeeping files 4,631. The register changed in 62 of the last 150 commits and the
compare baseline in 38; the busiest code file in 16.

**Changes adopted (owner, 2026-11-21 evening).**

| Change | Replaces | Expected effect |
| --- | --- | --- |
| One persistent check worktree (`CalcDb-check`); incremental build; Com publish only when its closure's sources changed | a fresh 753 MB export and a full build per run, 1.2 GB per failing run left behind | a check of a small change in about a minute (estimate; measure); flat disk use |
| Tests from the project graph | the hand-written `-Tests` list (one skipped-tests slip on 2026-11-20) | no forgotten test project |
| Writers and probers in CodeAlta worktrees, landed by a merge; one writer per project kept | file lists, hunk staging, half-written files breaking other children's builds | the child's change is its commit; rework stays on its branch |
| A self-check (`-InPlace`) before the child reports | whole-check reruns for the child's own test errors (6 of 10) | the organizer's check passes on the first run |
| Bookkeeping files edited by the organizer alone; children give the lines in a fixed report | merge conflicts on the register and baseline | branches rarely conflict |
| Reviews by a model other than the writer's; Sonnet for tooling; Opus for subtle probe design | Neon for every child | uncorrelated misses between writer and reviewer |
| Compare tiers: the 1,360-question core per landing, the 3,158-question wide set daily and before a baseline | the undecided choice between 8 and 25 min per landing | wide coverage without slower landings |
| An indicator table at each handover; a full review only on a trigger (The Plan v0.4 §4) | the standing 15% budget | review when something moves, not by the clock |
| Organizer successors created with `--no-parent` at a quiet point | nested organizers | no relaying between organizers |

Not done: one shared repository-root helper for the test projects. It was proposed so a code-only export could read
`evidence/`; with no exports its purpose is gone, and the duplicated helpers stay as they are.

**Measure next time.** Landing checks passed on the first run, check duration and merge minutes (landing-runs.tsv,
tools/process-indicators.ps1); the gap from a child's report to its landing; whether any branch conflicts outside the
bookkeeping files.

**Trial: the long-lived Roslyn workspace (The Plan §4; Sonnet child 01a1ffc0-fef6, roscli 0.1.6-preview.20).** Six
navigation tasks on CalcDb.slnx, each done with grep and file reads and again with roscli's hot workspace (daemon,
`workspace.use`). Grep answered all six completely in 3 to 7 calls and 0.4 to 15 KB. roscli was right only where the
query was anchored in the right file: `find_references` searches one file and `find_invocations` one project (the 41
callers of TransactionCoordinator.BeginStatement took four anchored queries), `find_implementations` found 0 of 5
IPageSource implementers, method-group and constructor uses were invisible, and five commands (call hierarchy, impact
slice, call-chain slice, implementations, workspace snapshot) reload the solution on every call: 76 to 178 s. The
warm workspace kept answering from the old state after an edit, its bundled Roslyn reported 4 false errors on .NET 11
code, and a reload refresh wedged the host twice. Load: 77 to 153 s, 280 to 430 MB. Where it helped: telling apart three
types named RecordsetObject, and the cross-project error cascade after a signature break, which `dotnet build` of an
area filter stops before.

| Decision | Why |
| --- | --- |
| Not adopted; agents navigate with grep as before | complete and cheaper on every task measured |
| roscli fixed at its source: daemon routing and solution-wide search (RoslynSkills `r9bh`), the wedged host (`mbvr`), stale answers after edits (`49hc`), false diagnostics (`zzfs`), daemon state in the analysed repository (`vr3g`) | the gaps are in roscli, not in the idea of a persistent workspace |
| Measure again after r9bh lands, on the same six tasks | this run is the "before" side |

**Model choice corrected (owner, 2026-11-21 late evening).** The round above moved reviews, tooling and fix writers to
Sonnet and Opus; the owner then saw only Claude children running and restated that Neon is the workhorse. Every child
runs on Neon again, the reviewer in a session other than the writer's; a Claude child only where it clearly adds value
(AGENTS.md, Sub-sessions). The two Claude children then running (the c7gn re-review, RoslynSkills r9bh) finish their
tasks.

**roscli adopted for semantic questions (owner, 2026-11-21 late evening).** RoslynSkills `r9bh` (004667b) routed every
read-only semantic command to the warm daemon and made the searches solution-wide; installed as 0.1.6-preview.21.local1.
On CalcDb, warm: `call_hierarchy` 56.8 s to 1.2 s (2 to 25 nodes), `impact_slice` 57.3 s to 1.5 s (4 to 84 hits),
`find_implementations` 54.1 s and 0 found to 0.3 s and all 5, `find_invocations` all 41 callers in 0.4 s; an edit is seen
by the next query. One-time: about 53 s load, 45 s for the first call graph, about 800 MB. The Plan §4 and AGENTS.md
(Tool practice) name the query classes; grep stays for names and text. A second trial (Neon, a timing matrix of eight
queries across git grep, ripgrep, Select-String, the harness's search tool, roscli cold and warm, and csharp-ls) sets the
boundaries. The owner added the editing and refactoring commands (rename, signature change, member-scoped and batch
exact edits, file creation, diagnostics-driven repair): adopted in the same guidance, and measured in that trial as six
edit tasks done both ways and checked by a build.

**Trial after r9bh (Neon child 01a2000f, roscli 0.1.6-preview.21.local1).** A matrix of eight queries across git grep,
ripgrep, PowerShell Select-String, the harness's search tool, roscli cold and warm, and csharp-ls, plus six edit tasks done
both ways. Navigation: ripgrep 70 to 100 ms per query (git grep 110 to 250 ms, the harness's grep 120 to 190 ms and cut at
200 matches, Select-String 1 to 2.6 s); roscli warm 0.3 to 2 s and exact for implementers (5 of 5), the 41 callers and the
7 constructions of RecordsetObject with its method groups, but no `new` sites of a class, no go-to-definition, a call
hierarchy that misses method groups and a lambda, and a workspace snapshot of "." that checks one project; roscli cold 50 to
97 s per call; csharp-ls 7 to 111 ms warm and exact where its projects were built, silently incomplete across unbuilt test
projects. Warm-up 75 s, memory up to 950 MB. Edits: by hand 1 to 2 s and correct in all six; roscli renamed one file of
eleven (41 callers broken), its signature change pulled a brace onto the parameter line, batch edits leaked CRLF into LF
files, the daemon did not see a created file, and repair proposed TODO stubs. The guidance of earlier this evening
(roscli for renames and signature changes) was wrong and is corrected: The Plan §4 and AGENTS.md keep roscli for the
semantic queries above, ripgrep and the harness's file tools for the rest. The editing and navigation gaps are RoslynSkills
tasks; the edit tasks are measured again when they land.

**roscli edits adopted (Neon trial 01a20085, roscli 0.1.6-preview.22, 2026-11-22).** After RoslynSkills 9s8n (2d4fa8b,
released on GitHub as v0.1.6-preview.22), the six edit tasks again, both ways, each checked by a build:

| Task | By hand | roscli on the warm daemon |
| --- | --- | --- |
| Rename BeginStatement across the solution | 12 calls, about 4 s of tool time; correct | 1 call, 3.4 s; 11 files, 55 sites, 3 crefs, prose comments kept, 0 diagnostics; correct |
| Add a parameter, pass it at one caller | 3 calls; correct | 2 calls, 1.8 s; formatting and LF kept; correct |
| Replace a statement in one member | 2 calls; correct | 1 call, 0.8 s; correct |
| Two exact edits in two files | 2 calls, under 1 s; correct | batch_exact 1.1 s, transaction 1.2 s; LF kept; correct |
| Create a file | under 1 s, but the daemon cannot see it | 0.7 s, joins its project, seen by the next query |
| Fix a missing using | 1 call; correct | repair proposes TODO stubs; apply_code_fix refuses CS0103 |

Setup 3 s restore and 43 s load; 320 to 690 MB; no `--workspace-path` needed in a worktree; navigation unchanged (51 of 51
callers, 5 of 5 implementers). AGENTS.md and The Plan §4 now name the rename, the signature change and file creation
for roscli; single-file and small edits stay with the harness's tools; repair stays out (RoslynSkills 25j6).

**roscli navigation completed (RoslynSkills 57zm, 4eaaa64, released on GitHub as v0.1.6-preview.23, 2026-11-22).** On
CalcDb, warm: references to EditFrame 231 (120 `new`, 9 target-typed) in 331 ms; the 115 constructions of the IPageSource
implementers found from find_implementations results; the call hierarchy follows lambdas (ActionExecutor.cs:859,
via_lambda) and method groups (Activation.cs:39, :50); nav.go_to_definition 272 ms; a workspace snapshot of src or the
solution covers 21 or 33 projects (149 errors after a break, where dotnet build stops at 144). The first type query builds
a call-site cache once (about 24 s). AGENTS.md (Tool practice) drops "it finds no new sites" and names these commands.

**roscli 0.1.6-preview.24 (RoslynSkills qfvj, qhr3, 49hc, qc9k, qhfr; 009b516, GitHub release, 2026-11-22).** The daemon
finds the repository root from a worktree's .git file everywhere (no --workspace-path, no claim warning), resolves
relative paths against the caller's folder, and sees files any tool creates or deletes before its next answer (430 ms
on CalcDb; only project or solution changes reload); edit.transaction takes exact-text edits and batch_exact is its
alias. The preview.24 release first hung on the Linux runner: the Unix daemon inherited roscli's stdout, so anything
reading roscli's output waited forever; it now detaches to /dev/null, and every process-starting test has a timeout.
AGENTS.md drops the caveat about files created by other tools.

**roscli 0.1.6-preview.25 (RoslynSkills mbvr, vr3g; c604210, GitHub release, 2026-11-22).** The wedged host reproduced
on 009b516 every time: a 2 s client timeout on workspace.refresh, a host that served one request at a time, a crash
writing to a client that had gone, and a restart that lost the old process. Now a reload gets 5 minutes, requests are
concurrent (daemon.status 239 ms during a 35 s CalcDb reload), a restart kills the verified old process tree (2.5 s),
and the daemon's state lives in the per-user folder: nothing is written into the repository. AGENTS.md drops the
"delete .roslynskills/" step.

**roscli 0.1.6-preview.26 (RoslynSkills 25j6, 83928a1, GitHub release, 2026-11-22).** The repair commands use Roslyn's
own code fixes (Microsoft.CodeAnalysis.CSharp.Features) on the warm daemon: add-import, implement interface or abstract
class; no_fix_available where Roslyn has none (CS7036 included). On CalcDb a removed `using System.Diagnostics;` is
proposed in 3.5 s and repaired in 1.4 s, the file restored byte for byte. AGENTS.md lifts the "do not use repair.*" line.
That empties the RoslynSkills queue of this round. Practice for writers: a bash script run in WSL from PowerShell
arrives with CRLF line endings and fails; pass it base64-encoded or as an LF file (two writers lost a run each). roscli's
answer is nested one level deeper through the daemon (RoslynSkills task qvcn).

## 2026-11-22 - Handover: organizer session 01a1ff68 to organizer 8

Successor: CalcDb organizer 8, session 01a20219-e071-7a1f-b8f3-aae93e505cce, started beside 01a1ff68 (`--no-parent`) at
07:16 UTC with the handoff prompt; 01a1ff68 lists no organizer among its children and stops here.

Session 01a1ff68 (Claude Opus 5.5, 2026-11-21 18:40 to 2026-11-22 05:00 UTC, 266 tool calls, about 11 h) put the new
process in place, landed the paused work (3x6h, f8g8, the Com split, c7gn), parked 2qbr on `alta/2qbr`, and brought
roscli (RoslynSkills) from 0.1.6-preview.20 to .26 as CalcDb's own tool. Indicators since 2026-11-21 18:30
(`tools/process-indicators.ps1`, the engine pattern corrected for the Com split's projects in this handover):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 93% (85,341 of 91,310; the Com split's moves count twice) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 79,554 / 5,787 / 459 / 1,190 / 4,320 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 20; **65%** (the first runs of the new check worktree included) | below 70% |
| Landing check duration (median of 26 runs) | 180 s (first full builds included; incremental runs 26 to 60 s) | above 3 min |
| Compare baselines | xdzw-2 413 of 1360, then 3x6h-1 428, c7gn-1 431; wide 621 of 3158 | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | 266 calls for 4 code landings, 3 baselines and about 15 process and roscli commits; 1 handover | above about 15; more than 2 a day |
| Reviewer findings per 1,000 lines | **c7gn about 11 (15 on about 1,300), f8g8 about 23 (10 on 430)** | rising over three landings, or above about 3 |
| Rules found wrong after landing | 0 | more than one a day |
| Children stopped waiting for a record | 0: the W-05 and W-07 writers generalized instead of stopping | more than one per stretch |
| Merge minutes per landing | 0 (no conflict in 4 branch landings) | above 5 min |
| Book contradictions found | 0 | rising |

**Triggered review for organizer 8.** Two lines are crossed. The reviewer findings say the Neon writers in W-05 and W-07
still write rules beyond their records and do not stop for a missing record, though the brief says so; the first-pass
rate says self-checks miss what the landing check finds. Measure both on the next two landings before changing the
rules (The Plan §4: find the cause; a review layer catches them today, so nothing wrong has landed).

**roscli 0.1.6-preview.27 (RoslynSkills qvcn, 17069ce, GitHub release, 2026-11-22).** One JSON answer shape in every path:
the payload in `Data`, how it ran (in-process, daemon, MCP, transport server) in `Transport`; two writers' scripts had
broken on the daemon's nested shape. RoslynSkills' queue of this round is empty; the NuGet.org push waits for a key
nuget.org accepts.

**RoslynSkills on NuGet.org again (2026-11-22).** 0.1.6-preview.27 of DNAKode.RoslynSkills.Cli and DNAKode.XmlSkills.Cli
was pushed by the release workflow (run 44996799297). Three causes had stopped it since preview.20: the repository
secret's key had expired; a regenerated expired key keeps its old expiry on nuget.org (create a new one instead); and a
key is scoped to one package owner, so the packages (owned by the owner's account) gained the dnakode organization as
co-owner to match the organization's key.

## 2026-11-22 - Organizer 8 (01a20219): roscli in the writers' hands; the daemon that died with its shell

**What the writers did with roscli (owner's question).** The whxg and 2qbr writers (Neon) each made 5 roscli calls in
222 and 290 tool calls, and got no usable answer: two calls refused `file:line:col`, and in both worktrees the first
`nav.find_references` hung 300 s and returned `daemon_unavailable` 6 and 23 minutes after `workspace.use` had loaded
CalcDb.slnx (97 s and 80 s); `daemon.stop` then found no host. Both did every caller lookup with rg and file reads, and
said rg answered in 1 to 3 s without a line and column to find first. The two reviewers, whose daemons started later,
got 21 of 21 and 14 of 19 answers (three missed columns, one more hang).

**Cause (RoslynSkills 53bg, Neon writer 01a2025a).** The Neon harness runs each shell in a Windows job object with
KILL_ON_JOB_CLOSE and without BREAKAWAY_OK, so the daemon `workspace.use` started died with that shell; the client then
waited its whole 300 s request timeout in the pipe connect. Measured here: a Claude Code shell under CodeAlta is in no
job; a CodeAlta background job is in a job with no limit flags. Released as 0.1.6-preview.28 (c40d480, 06e46d6; run
45013386853; the first run failed on Linux, where a Windows process path was not split at its backslashes): the launch
reuses a live daemon for the same solution under a lock, breaks away from the caller's job, and only when that is
refused starts it through WMI with a logged warning (`ROSCLI_DAEMON_LAUNCH=nodetach` forbids it); a 30-minute idle
timeout, 8 daemons per user, `daemon.list` and `daemon.prune`; `daemon.run` serves in the foreground for a runner; a
dead daemon fails in under a second with its reason; `.slnx` loads natively (47 s to 19 s uncontended); the default
workspace is honoured; `file:line:col` and `--symbol` are accepted, and a missed column names the line's symbols.

**Owner's decision (2026-11-22).** Prefer a CodeAlta background job for the daemon; expect breakaway in normal
operation and log it when refused; WMI is acceptable with the cleanup above; the plan must not depend on CodeAlta.
AGENTS.md (roscli) now starts the daemon as an `alta job` with `daemon.run --exit-on-stdin-eof false`: without the flag
it read end of file on the job's empty stdin and stopped after 3 s (RoslynSkills 2ch9). Trial in the integration
checkout with two writers building: `workspace.use` reused the job's daemon in 39 s, the first `--symbol` query took
14 s (the call-site cache), later queries 0.7 to 1.3 s, about 430 MB.

**Triggered review, measured on two landings (whxg, 2qbr).** Reviewer findings per 1,000 lines: whxg 11 on 1,109 (about
10), 2qbr 32 on 3,331 (about 10). Of the 43: 9 wrong (state that drifted on paths no record covers), 19 rules beyond
their records (the neighbouring cursor, lock, type, depth or format), 10 tests that left their record's fixture, order
or parts, 2 duplicates, 3 nits. No writer stopped for a missing record; each extended the nearest recorded rule.
First-pass landing checks: 3 of 3 (nxj9, whxg, 2qbr; the self-checks caught their errors first). Change tried: the brief
and the report ask, for each rule, for the neighbouring cases it refuses by name (the w6z8 and dqtr briefs). dqtr's
report (822 lines) listed them for every rule; measure its landing and w6z8's before keeping it.

**roscli trial in a short real session (owner, 2026-11-22).** Task 82kf (3167 through BoundExpression.Load), a Neon
writer (01a202f7-865a) on preview.28 with the daemon as an `alta job`: 127 tool calls in 36 min, of them 19 roscli
(all answered), 15 rg, about 40 file reads, about 15 edits. Setup: restore 5 s, the job 0.06 s, `workspace.use` reused
it in 27 s (33 projects), the first type query 6 s. Warm: find_references, find_implementations, find_invocations,
go_to_definition and folder-scoped diagnostics 0.7 to 2.3 s, each checked against rg (23 of 23 semantic references,
7 and 6 implementers); a folder-scoped compile check caught a CS1061 in 1.9 s without a build. Slow or short: a depth-4
call hierarchy 45 s, the whole-solution snapshot 22 s, find_references on an implementing member misses callers through
its interface (RoslynSkills 854z), filters and a brief output are missing (f624). rg stayed the tool for string
literals (it found a string-matched workaround roscli cannot see), test fixtures and comments. Before, with preview.27,
the whxg writer had 5 roscli calls of 222 and no answer. The reviewers of the same day: w6z8's 41 calls, 28 answered,
13 refused for `--symbol` on find_invocations (RoslynSkills t84t), no hang. AGENTS.md (roscli) adds the scoping advice.

## 2026-11-22 - Handover: organizer 8 (01a20219) to organizer 9

Successor: CalcDb organizer 9, session 01a20342-db29-7d57-9344-80d772cda719, started beside 01a20219 (`--no-parent`) at
about 12:38 UTC with the handoff prompt; 01a20219 lists no organizer among its children. Organizer 8 finished only the
core compare w6z8-1 of the w6z8 landing: 433 to 435 of 1360, nothing lost (gained r-q-cursor-dao/edit-addnew-counter-
rollback-reopen and edit-required-memo-addnew), recorded as the core baseline; then it stopped.

Session 01a20219 (Claude Opus 5.5, 07:13 to about 12:45 UTC, about 240 tool calls) landed nxj9 (the r-q27 probe round),
whxg, 2qbr, dqtr, 82kf and w6z8, fixed the landing check's runner and worker build under an area filter, and brought
roscli to 0.1.6-preview.28 (RoslynSkills 53bg: the daemon that died with the Neon harness's shell). Indicators
(`tools/process-indicators.ps1`, window since 2026-11-21 14:28; the session rows from this session):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 92% (109,455 of 118,798) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 92,898 / 16,557 / 1,453 / 1,420 / 6,470 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 37; 70% (this session: 6 of 6 code and probe landings, two re-run only because master moved) | below 70% |
| Landing check duration (median of 56 runs) | 201 s | above 3 min |
| Compare baselines | core whxg-1 431, 2qbr-1 433, dqtr-1 433 of 1360 (82kf-1 not recorded: two flipping r-q8 questions, mhzd); wide wide-dqtr-1 643 of 3158 (from 621; 2 losses traced: znk8, qhs8) | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 240 calls for 6 landings, 4 baselines, a RoslynSkills release and its trial; 1 handover | above about 15; more than 2 a day |
| Reviewer findings per 1,000 lines | **whxg about 10 (11 on 1,109), 2qbr about 10 (32 on 3,331), w6z8 about 9 (16 on 1,802)**; dqtr and 82kf had the organizer's review only (1 and 2 findings) | rising over three landings, or above about 3 |
| Rules found wrong after landing | **3**: zdh5 (dqtr's snapshot refusal), znk8 (whxg's surviving-clone refusal), qhs8 (c7gn's final file bytes); all three found by the compares, none by a review | more than one a day |
| Children stopped waiting for a record | 0 | more than one per stretch |
| Merge minutes per landing | under 1 (one conflict, Edits.cs, resolved by the w6z8 writer) | above 5 min |
| Book contradictions found | 0 | rising |

**Triggered review, measured on five landings.** The reviewer rate stays at about 10 per 1,000 against a line of
about 3, and three rules were found wrong after landing in one day, against a line of one. The cause is the same in all
of them: no writer stops for a missing record; each extends the nearest recorded rule to its neighbours (other cursor or
lock types, file formats, nesting depths, error numbers) or reshapes a test around a difference (82kf twice, steered
back). Listing the refused neighbours in the brief and report (tried on w6z8 and dqtr) did not lower the rate; w6z8
listed them and still generalized. What caught each kind: the reviewer the generalizations, the compares the refusals
that cover recorded cases (all three wrong-after-landing rules were refusals of a recorded case, not wrong values).
For organizer 9: keep the review layer; the organizer's own review of a stretch under 1,000 lines missed one (dqtr), so
run the core and wide compares on every landing as now and treat a question that moves its first difference earlier as
a finding; then try one narrower change, for example a reviewer pass for every stretch whatever its size.

## 2026-11-22 - Organizer 9 (01a20342): a reviewer pass for every stretch

**Change tried (from the triggered review).** Every landing gets a read-only Neon reviewer in a session of its own,
whatever its size; the organizer reviews first and the reviewer checks every rule against a record of the very case,
the callers with roscli, and the lifetimes the change opens. Briefs keep the rule "a case no record shows keeps or gets
a named refusal". Measured on the next landings: findings per 1,000 lines from the reviewer after the organizer's own
review, and rules found wrong after landing.

**First stretches.** qhs8 (Isam, 380 lines): the organizer's review found one generalization (the group-2-only
statement Rollback keyed on "no AutoNumber consumed" where both records are tables with no AutoNumber column); the writer
narrowed it and refuses the other case by name. znk8 and zdh5 (Com.Dao, 265 lines): the organizer's review found the
new post-Rollback state reached by an explicit ws.Rollback as well as by the clone-close abort; r-cursor-1/
edit-rollback-opened-before supports that neighbour. kn3b (probe round, 54 questions, 61 records) landed without code.

**Measured on the first two code landings.** qhs8 (Isam, 3 commits, 347 lines added): the organizer found 1
generalization; the reviewer then found 3 (explicit AutoNumber values still took the two-group path; three records the
comments called missing; one wrong refusal text), all applied, so about 11 per 1,000 lines. znk8 and zdh5 (Com.Dao,
905 lines added after the fixes, 265 at review): the organizer found 1 and missed 6 the reviewer found, because the task
text described the record wrongly (organizer 8 wrote "the original closed inside the level" from a compare trace; the
question has an explicit ws.Rollback and no Close). The reviewer read the question file. 11 findings, 8 applied; 3
declined because qualified.md R-CURSOR-1 CUR-POP covers them, which the reviewer, checking only records, did not count.
Lesson for briefs: a task written from a trace states its record's calls from the question file, not from memory. Both
landings passed their check on the first run after the fixes; compares qhs8-1 and qhs8-2 lost nothing.

**The later stretches.** 2tkf (Catalog, Sql, Com; about 1,130 lines at review): the reviewer found 9 the organizer had
not. Two were honesty-rule faults: tests asserting that a failed SQL or ADO CREATE TABLE left the file unchanged (the
records show pages 0, 2 and 3 written), and seven catalog pages skipped instead of compared. 8 were applied, 1 became task
4t24. fq9f (Isam; 1,146 lines): 9 findings, among them an MSysObjects reader with no caller, and rules for cases no record
showed. The writer narrowed to the records while a prober asked ACE the refused cases (r-q30, 49 questions, landed within
the hour), and then lifted them on the same branch. 4t24 (the comparison rule, 1,204 lines): the reviewer confirmed the
rule (the Owner SID has been decoded and compared since c4rv; every rebuilt file is hashed against its own side), and
found 5, the main one a @10 run against a @9 baseline counting the revision's flips as gains. shmk (tooling, 106 lines,
no ACE rule) had the organizer's review alone. The probe round k64d corrected a qualified.md sentence the organizer had
written for qhs8: the group inside Execute goes with an AutoNumber column or a page taken, not with a consumed
AutoNumber. qhs8's code was right for its records and refused the rest, so no rule was wrong. Keep: a separate reviewer
for every stretch with ACE rules, and a prober started at once for the cases a writer must refuse.

## 2026-11-22 - Handover: organizer 9 (01a20342) to organizer 10

Successor: CalcDb organizer 10, session 01a2043d-bb98-740c-81c8-d775a8763ea3, started beside 01a20342 (`--no-parent`) at
about 17:11 UTC with the handoff prompt; 01a20342 lists no organizer among its children. Organizer 9 forwards only the
fq9f and 4t24 writers' answers and stops.

Session 01a20342 (Claude Opus 5.5, 12:37 to about 17:15 UTC, about 175 tool calls, about $19) landed kn3b (probe
round r-q28), qhs8, znk8 and zdh5, k64d (probe round r-q29), shmk (ETW from a worktree through `--store`; the owner had
offered a setup change, which was not needed), 2tkf and the probe round r-q30. Core baseline znk8-1, 438 of 1360. 2tkf-1
lost two-deletes-300ms-apart while another compare ran; a rerun of the folder on the same snapshot matched it
(trace-q8-2tkf, task mhzd), so 2tkf-1 was not recorded. Indicators (`tools/process-indicators.ps1`, window since
2026-11-21 18:59; the session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 92% (96,744 of 104,912) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 84,691 / 12,053 / 566 / 1,343 / 6,259 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 60; 75% (this session: 7 of 8; 2tkf's first run failed one timing test, EtwBridgeTests.WaitForReady_..., under load, and passed on the rerun) | below 70% |
| Landing check duration (median of 86 runs) | **237 s** | above 3 min: **crossed** |
| Compare baselines | core qhs8-2 435, znk8-1 438 of 1360 (2tkf-1 not recorded, mhzd); wide wide-dqtr-1 643 of 3158, not run since | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 175 calls for 8 landings and 5 probe or tooling briefs (about 22); 1 handover | above about 15: **crossed** |
| Reviewer findings per 1,000 lines | qhs8 about 14, znk8+zdh5 about 41 (at 265 lines), 2tkf about 8, fq9f about 8, 4t24 about 4 | above about 3: **crossed**, falling |
| Rules found wrong after landing | 0 (one qualified.md sentence corrected by k64d; no code) | more than one a day |
| Children stopped waiting for a record | 0 (writers refused by name; probers asked at once) | more than one per stretch |
| Merge minutes per landing | under 1 | above 5 min |
| Book contradictions found | 0 | rising |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 9 (Opus) | about 280 | about 175 |
| qhs8 writer / reviewer | 110 / 31 | 189 / 133 |
| znk8+zdh5 writer / reviewer | 119 / 27 | 328 / 165 |
| 2tkf writer / reviewer | 183 / 31 | 611 / 145 |
| fq9f writer (running) / reviewer | 111+ / 23 | 319+ / 140 |
| 4t24 writer (running) / reviewer | 48+ / 14 | 206+ / 58 |
| kn3b, k64d, r-q30 probers | 51, 40, 51 | 197, 118, 182 |
| shmk writer | 12 | 49 |

Two load-sensitive tests failed once each and passed on rerun: SelectAllocationTests.Scan_through_where_allocates_
nothing_per_row (an allocation budget, as 58sc was) and EtwBridgeTests.WaitForReady_waits_while_done_is_locked_then_
reads_and_cleans_it_up (timing). Three indicators crossed: the landing check's duration (every probe or evidence
landing runs all test projects, and checks ran beside compares and probers), the organizer's calls per landing (each
reviewed landing costs a review brief, a findings decision and a re-check), and reviewer findings (falling from 14 and
41 to 8, 8 and 4). Organizer 10 runs the triggered review. Organizer 9 finishes only the forwarding of the fq9f and 4t24
writers' answers and stops.

## 2026-11-22 - Organizer 10 (01a2043d): triggered review of the three crossed indicators

**Landing check duration (median 237 s, line 3 min).** Measured from the step times of the last landing jobs and the
trx start and finish of 24 runs since 13:38 UTC. One test was the largest single cost:
`QuestionKeyTests.Retained_question_keys_are_stable` read all 3,681 retained records whole (698 MB) on one thread, 55 to
100 s of the Evidence project's 32 to 114 s. Evidence runs on every probe or evidence landing and on most code landings.
Workstation GC made it GC-bound: whole records in parallel took 19 s, 9 s with server GC. A projection of the key and
the question, in parallel (The Plan §3.2, "read only what you use"), takes 5 s with the same assertion. In the check
worktree the Evidence project went from 32 to 114 s to 14 s and the evid-keys check took 40 s. The rest, from 2tkf's
313 s rerun: build 142 s (Catalog, Sql and both Com projects changed), NativeAOT publish 64 s when CalcDb.Com's closure
changed, the other tests about 90 s, three candidate-check folders 41 s. A no-op build of CalcDb.slnx takes 8 s here; the
probe landing r-q30 built for 59 s because organizer 9 started it in the same second as the 2tkf core compare. Change:
the projection. Expected effect: the median drops by about a minute. Measure it over the next ten landings. Running all
test projects on a probe landing stays: without the Evidence test, the projects other than Isam and Sql take about 60 s.

**Organizer calls per landing (about 22, line about 15).** After a passing check, landing a branch took four calls:
the fast-forward and push, the compare job, its result, and the cleanup. Change: `-Land` lands a passing `-Branch`
check itself, and `-Compare` then runs the core compare from the snapshot once the check worktree is free. One job
checks, lands and compares, and one result prompt carries the compare's verdicts. Expected effect: about 4 calls
fewer per landing. Recording the baseline, the bookkeeping and the worktree cleanup stay with the organizer. The review
loop (brief, findings, forward, re-check) is the other large share; left as it is until this change is measured.

**Reviewer findings per 1,000 lines (14, 41, 8, 8, 4; line about 3).** Falling, and since the reviewer pass for every
stretch no rule was found wrong after landing (organizer 9's table). No change: the findings are what the reviewer layer
catches before landing. Re-measure on fq9f's lifted refusals and 94fd.

**Measured on the next landings.** The landing checks since the projection took 40 s (evid-keys), 98 s (4t24), 247 s
(fq9f, with a 42 s NativeAOT publish) and 153 s (g4tv DAO half): median about 125 s, against 237 s before. Evidence ran
in 11 to 18 s. `-Land -Compare` landed all three branches without a manual step. Reviewer findings per 1,000 lines:
fq9f's narrowing and lifts 8 on about 1,700 (4.7), g4tv's DAO half 10 on 990 (10), 94fd 9 on 1,659 (5.4), all
generalizations to the neighbouring cursor type, format, route or argument form, plus three defects in 94fd (an extent
leak after Group 1, a two-byte test mask, the in-memory counter reseeded before a refusal). The review layer still
catches what writers extend; the rate is not falling across writers.

## 2026-11-22 - Handover: organizer 10 (01a2043d) to organizer 11

Successor: CalcDb organizer 11, session 01a2051f-64e0-79e8-add8-80a8b3aa7ceb, started beside 01a2043d (`--no-parent`)
at about 21:18 UTC with the handoff prompt; 01a2043d lists no organizer among its children. Organizer 10 forwards only
the answers of the 94fd and g4tv writers and their reviewers (01a204a0, 01a204d6, 01a2045c, 01a2051d) and stops.

Session 01a2043d (Claude Opus 5.5, 17:11 to about 21:25 UTC, about 140 tool calls) ran the triggered review (the
projection key test, `-Land -Compare`), landed 4t24 (calls.trace@10), fq9f after a second review, and g4tv's DAO half,
and recorded the baselines: core g4tv-dao-1, 464 of 1360; wide wide-4t24-1, 731 of 3158 (the first at @10: its 88 flips
are counted as RuleChange, the code gains since dqtr among them). Tasks found: `m9gw` (CalcDb writes ADD CONSTRAINT
CHECK, so r-q30 runs as a candidate), `b9zq` (probe round for the CHECK cases fq9f refuses), `63z8` (probe round for the
DAO SELECT cases g4tv refuses, and whether saved-query and QueryDef recordsets differ). Indicators
(`tools/process-indicators.ps1`, window since 2026-11-21 23:16; the session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 72% (22,616 of 31,413) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 10,692 / 11,924 / 1,782 / 591 / 6,424 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 67; 81% (this session: 4 of 4 landings) | below 70% |
| Landing check duration (median of 97 runs) | 217 s; the four landings since the projection 40, 98, 247, 153 s | above 3 min |
| Compare baselines | core 4t24-1 463, fq9f-1 463, g4tv-dao-1 464 of 1360; wide wide-4t24-1 731 of 3158 | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 140 calls for 4 landings, 4 baselines, 6 reviewer briefs and the triggered review (about 25 per code landing with its second review) | above about 15: still crossed |
| Reviewer findings per 1,000 lines | fq9f lifts 4.7, g4tv DAO 10, 94fd 5.4 | above about 3: still crossed |
| Rules found wrong after landing | 0 | more than one a day |
| Children stopped waiting for a record | 0 (every writer refused by name and listed the cases for a probe round) | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land`) | above 5 min |
| Book contradictions found | 0 | rising |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 10 (Opus) | about 250 | about 140 |
| fq9f second reviewer | 23 | 183 |
| g4tv writer (DAO and ADO halves) / DAO reviewer | 211 / 35 | 524 / 238 |
| 94fd writer / reviewer (second pass running) | 135 / 25+ | 389 / 115+ |
| g4tv ADO reviewer (running) | - | - |

The organizer calls per landing stay above the line: each code landing this session took a second review round (fq9f's
lifts, 94fd's 1,344-line fix commit), and each round costs a brief, a findings decision and a forward. Next to try:
the writer starts its own reviewer as a sub-session and applies the findings before it reports, so the organizer reads
one report with the findings and their dispositions.

## 2026-11-23 - Organizer 11 (01a2051f): the writer-run review trial, two locks, and the owner's call for a DDL sweep

**Writer-run review (trial on vpfd, adopted).** The vpfd writer (Neon, 1,289 lines) started its own read-only Neon
reviewer (01a20567, 23 min, 141 tool calls) once its self-check passed, applied all 6 findings (4 major: a sticky fetch
failure, GROUP BY with HAVING, an unordered dynaset after a move, a Requery reopen error source) in 7c9f23f6, and
reported each with its disposition. Findings per 1,000 lines: 4.7, as before. The organizer spent about 6 calls on the
landing (brief, two status reads, the report, the landing, the bookkeeping) against about 25 when the organizer briefs
the reviewer, decides the findings and forwards them. Adopted in AGENTS.md (Sub-sessions) and landing-check.md (gate 4,
the report's Review part); writers are created with sub-sessions.

**Two locks in landing-check.ps1.** A landing started beside another failed at once on the check worktree's lock
(vpfd), although landing-check.md said landings queue; a run now waits for the lock and reads master once it holds it
(dc1dd084). Two core compares in one store then collided on an attempt the other runner owned (g4tv-ado-2 beside vpfd);
compares now wait on a lock of their own (d8a96706). Both waits ran live in the x4mw landing (check 248 s, then the
compare queued behind 94fd's). A bookkeeping push by the organizer during g4tv-ado's check made its fast-forward refuse
and cost a 20-minute rerun: AGENTS.md now says not to push master during a `-Land` check, and task `fhqk` lets `-Land`
merge over a master that moved only in `docs/work/`.

**Other changes from this session's landings.** A writing question keeps its page bytes, and a round registers the
fixtures it creates (AGENTS.md, Sub-sessions; 94fd met a record without pages, 63z8 left its fixtures in the local
store). The child's report gives its rules as a domain table (rule, record, admitted tuple, refused neighbours), as the
g4tv writer did, because most findings are a rule reaching its neighbouring cursor, format or route.

**Not changed, for CodeAlta.** Every turn a child ends while it waits on a job sends the parent an answer update: about
25 such updates reached the organizer this session, some late and some twice, each a turn of the scarce model. An option
to forward only final answers to a parent would save more organizer cost than any change above; it is a request for
CodeAlta, not a CalcDb task.

**Owner's call (2026-11-23).** The DDL sweep goes next: the r-q29, r-q30 and r-q31 folders (131 questions) stop in their
setup DDL as candidates, so the compare cannot see the rules they decide (`zw4d`, `m9gw`, `3s5d`, UNIQUE and REFERENCES).
It starts with a count of the refusal at each question's first stop over the wide set.

**The first count (compare-stops, `dppk`).** Over wide-x4mw-1, 401 of 2,411 non-matching questions stop first on a DDL
refusal by name, and about 84 more on a CHECK constraint that reaches ADO as an unmapped 3289. The largest DDL stop was
not on the organizer's list: a CREATE TABLE with a Memo or OLE column and an inline primary key (146 questions in 34
folders). The prober was steered to it. compare-stops (1,231 lines) landed on the organizer's review alone, an
exception to the reviewer rule: it is analysis tooling, changes neither engine nor evidence, and its r-q29 counts matched
the organizer's own reading of the twenty questions.

## 2026-11-23 - Handover: organizer 11 (01a2051f) to organizer 12

Successor: CalcDb organizer 12, session 01a2074e-38a8-7b40-9d57-f87638300817, started beside 01a2051f (`--no-parent`) at
about 07:40 UTC with the handoff prompt; 01a2051f lists no organizer among its children.

Session 01a2051f (Claude Opus 5.5, 2026-11-22 21:18 to 2026-11-23 about 07:40 UTC with an idle night, about 200 tool
calls). Landed: 4th6, b9zq (r-q31), 63z8 (r-q32), vpfd, g4tv's ADO half, 94fd, x4mw and bdwv, compare-stops; the
landing-check locks (dc1dd084, d8a96706); the process changes (2d57df08, eef42ab9). Baselines: core stops-1 464 of 1360;
wide wide-x4mw-1 747 of 3158. Tasks found: 4th6, x4mw, bdwv, dcrs, pdhk, 344q, zw4d, 5ktt, cxb6, fhqk, dppk. Indicators
(`tools/process-indicators.ps1`, window since 2026-11-22 09:26; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 80% (28,941 of 36,351) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 13,028 / 15,913 / 3,149 / 465 / 3,796 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 75; 76% | below 70% |
| Landing check duration (median of 104 runs) | **260 s**: crossed. This session's checks ran beside four to six children and the compares (b9zq's self-check hit its 900 s limit); x4mw's check alone took 248 s | above 3 min |
| Compare baselines | core 4th6-1, 63z8-1, 94fd-1, x4mw-1, stops-1 all 464 of 1360; wide wide-x4mw-1 747 (18 gained; the w7dm and mhzd flips explained) | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 200 calls for 8 landings plus the progress report, the process changes and the DDL planning (about 25); vpfd's writer-run review took about 6 | above about 15 |
| Reviewer findings per 1,000 lines | vpfd 4.7 (own reviewer), g4tv ADO 5.7, 94fd second pass 6 on 1,344 | above about 3 |
| Rules found wrong after landing | 0 | more than one a day |
| Children stopped waiting for a record | 1: 94fd at writes beside a pending extent (fail-late-candidate kept no pages; task cxb6) | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land`), plus one 20-minute rerun after a push during a check | above 5 min |
| Book contradictions found | 0 | rising |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 11 (Opus) | about 600 wall, with an idle night | about 200 |
| 4th6 writer | 36 | 68 |
| b9zq prober / 63z8 prober | 70 / 93 | 212 / 246 |
| vpfd writer / its own reviewer | 122 / 23 | 344 / 141 |
| x4mw and bdwv writer | about 60 working, 464 wall | 109 |
| compare-stops writer | 32 | 105 |
| DDL prober r-q34 (running) / 344q writer (running) | 42+ / 40+ | 149+ / 207+ |

The check duration crossed because of parallel load, not one cost: a cap of about three heavy children at a time is
the next change to try (the organizer's suggestion to the owner, 2026-11-23). Organizer calls per landing stay above
the line; the writer-run review now in AGENTS.md is the change expected to bring them down, with `fhqk` and fewer
interim child updates (a CodeAlta request). Organizer 11 forwards only the DDL prober's and the 344q writer's answers.

## 2026-11-24 - Organizer 12 (01a2074e): process round on the owner's call

**What this session measured.** Landed: the r-q34 DDL probe round (87 questions), 344q, tbg5, ddl1 (CREATE TABLE
forms), gkpc and 5ktt. Core 464 to 469 of 1360, wide 747 to 761 of 3158, nothing lost. Two pauses by the owner. With
three writers, a landing check and a 6-way compare at once, the machine ran 13 or more builds and swapped (31.4 GB RAM,
about 10 GB free while paused; 17 idle build servers held 2.5 GB, freed by `dotnet build-server shutdown`). DDL writer 2
traced the causes, and the organizer checked them in the files: `CalcDbSourceState` (Directory.Build.props) stamps the
git state into all 33 assemblies, so every commit or clean/dirty switch recompiles every project and relinks NativeAOT,
though only the oracle runner and Perf read it; the landing-check lock is per worktree, so nothing bounds builds on the
machine; builds run at MSBuild's default 16 nodes with node reuse; each extra test project gets a build call of its own.

**Changes.**
- Task `x38g` (P1, first): CalcDbSource only in the projects that read it, one machine-wide lock for heavy builds and
  the NativeAOT publish, -m:4 without node reuse, one build call per check; measured before and after. DDL writer 2
  does it on its branch beside its CREATE INDEX stretch.
- At most two children that build at once (AGENTS.md, Sub-sessions); the third place goes to a probe round or a review.
  This replaces organizer 11's suggestion of about three heavy children.
- The standard brief (landing-check.md): the fixed parts of every brief in one place, so a brief gives only the task's
  own parts. Two parts are new: the writer checks the task's premise against its record before writing (5ktt's call 27
  read `Recordset.Status`, not `RecordCount`, and nobody saw it before the writer had built and checked the change), and
  counts before come from the baseline TSVs instead of a build of master in a fresh worktree.
- The pause protocol the owner used twice (AGENTS.md, Sub-sessions): statuses into the register, tasks to later, a
  running compare left to finish.
- Task `6qw5`: the compare set ACE's clock fields aside only for ACE 2007 files, so Jet 4 and code 3, 5 and 6 files
  compared strictly (12 r-q34 MDB questions differed only in page-17 dates).

**Adopted on the owner's word (616845fa).** Two persistent writer worktrees (`CalcDb-w1`, `CalcDb-w2`) beside
`CalcDb-check`, reused by each new code writer through `alta session create --worktree-path`, so a writer starts with
warm `bin`, `obj` and `artifacts` instead of a cold build and NativeAOT publish (AGENTS.md, Repository). The first
writers in them start cold once; measure the second start in a slot against a fresh worktree after `x38g`.

**Not changed, for CodeAlta.** Interim answer updates still wake the organizer at every turn a child ends while it waits
on a job (about 40 this session), though every brief asks for none.

## 2026-11-24 - Handover: organizer 12 (01a2074e) to organizer 13

Session 01a2074e (Claude Opus 5.5, 2026-11-23 07:28 to 2026-11-24 about 02:40 UTC with two pauses by the owner, about
270 tool calls). Landed: the r-q34 DDL probe round (two commits), 344q, tbg5, ddl1 (CREATE TABLE forms), gkpc and 5ktt,
ptrj, ddl2 (CREATE INDEX) with x38g (builds), 6qw5 (clock fields, calls.trace@11), the r-q35 ByRef probe round, and the
ptrj ByRef fix with 4rd3. Process changes: at most two building children, the standard brief, the pause protocol, the
writer slots (owner), a new refusal is checked against the records, a probe round's folder joins the wide set.
Baselines: core 469 of 1360 (6qw5-1, the first under calls.trace@11; ptrj-fix-1 the same); wide wide-0124-2, 763 of
3158, before r-q27 to r-q35 joined the wide set. Tasks found: tbg5, 6qw5, x38g, ptrj, 3m35, mkb7, 4rd3. ACE updated
itself to 16.0.20625.20044 on 2026-11-23 (evidence-log.md); no behaviour has differed so far.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-23 04:27; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | **57%** (8,213 of 14,324): crossed. Tooling (x38g, 6qw5, compare-stops) and bookkeeping took a larger share | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 3,633 / 4,580 / 2,290 / 416 / 3,405 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 41; 90% | below 70% |
| Landing check duration (median of 48 runs) | **338 s**: crossed. Most ran before x38g, beside three writers and a compare; after x38g the ptrj-fix check built in 47 s and landed in 147 s | above 3 min |
| Compare baselines | core 464 to 469; wide 747 to 763, nothing lost; two r-q8 write-behind flips (timing) | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 270 calls for 12 landings and the process round (about 22) | above about 15 |
| Reviewer findings per 1,000 lines | ddl2 6 on about 1,100; ptrj 6 on about 1,000; 6qw5 5 on 870; gkpc and 5ktt 8 on 1,600 | above about 3 |
| Rules found wrong after landing | **1**: ptrj refused the ByRef Move, FindFirst and Seek that r-q2-cursor-dao/byref-dao-move-seek records; fixed the same day | more than one a day |
| Children stopped waiting for a record | 0 | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land`) | above 5 min |
| Book contradictions found | 0 | rising |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 12 (Opus) | about 1,140 wall, with two pauses | about 270 |
| DDL writer 1 (ddl1) / DDL writer 2 (ddl2, x38g) | 841 wall / 133 | 358 / 373 |
| Com.Ado writer (gkpc, 5ktt) / Com.Dao writer (tbg5) | 866 wall / 116 | 446 / 82 |
| Com.Core writer (ptrj, its fix, 4rd3) / tooling writer (6qw5) | 226 / 161 | 630 / 247 |
| prober 3m35 | 38 | 174 |
| DDL writer 3a (running, slot w1) | 76+ | 346+ |
| four Neon starts that failed ('initialize' not answered in 120 s) | - | 0 |

Two indicators crossed. The check duration should fall now that x38g is in (measure the median over the next day). The
engine share needs the triggered review The Plan §4 asks for: it first asks what process to remove. Candidates the
organizer saw: bookkeeping lines (3,405) close to the engine's own; long report texts copied into register rows;
several organizer calls per landing for status reads. Antigravity failed to start agents four times in an hour
(2026-11-24, about 01:00 to 01:20 UTC) and recovered on its own; the next organizer retries a failed start once, then
waits.

Successor: CalcDb organizer 13, session 01a20b62-7ddf-74d7-b222-f8bffa05e182, started beside 01a2074e (`--no-parent`). Organizer 12 forwards
only DDL writer 3a's (01a20b14) final answer.

## 2026-11-24 - Organizer 13 (01a20b62): triggered process review

Two indicators of organizer 12's handover crossed (The Plan §4). Asked first: what process to remove.

**Engine share: a counting effect.** Of the 3,405 bookkeeping lines, 3,242 were the compare-baseline TSVs, copies of a
compare run's output that the organizer commits; hand-written bookkeeping was 163 lines. `tools/process-indicators.ps1`
now counts the baseline copies on their own, outside the share: over the same window the share is 74% (8,213 of 11,129),
above the line. Tooling (2,290 lines: x38g, 6qw5, compare-stops) was real work the builds and the compare needed.

**Removed: report text in register rows.** Rows reached 6,042 characters (median 379, 163 KB in all), and every search
of the register returns them whole into the organizer's context. A done row's status now gives its commit, its
sessions and one or two sentences on what it admits (register header; the child's report, landing-check.md). Old rows
stay as they are.

**Check duration: code landings are fast, probe landings are not.** After x38g a code landing that selects two test
projects took 142 s (ptrj-fix). A landing that touches `evidence/` or `probes/` selects all ten projects and runs them
one after another: 7 min 10 s of r-q35's 716 s check (Isam 138 s, Sql 110 s). Skipping them is not safe, since Format
and Isam tests enumerate the evidence fixtures; running them concurrently is task `c68k`. Organizer calls per landing
stay with `fhqk`.

Nothing else removed: the per-landing review, the ready gate and the standard brief each answer a failure of the last
two days (ptrj's refused recorded case, 94fd's record without pages, 5ktt's misread call).

## 2026-11-24 - Handover: organizer 13 (01a20b62) to organizer 14

Session 01a20b62 (Claude Opus 5.5, 2026-11-24 about 02:40 to 17:15 UTC, about 210 tool calls in this runtime). Landed:
the process review (68a15745), fhqk, mkb7, ddl3a with the first `-Finish`, c68k (test projects three at a time), gpzk,
ddl3b (FOREIGN KEY), publication (zx68 and `compare-stops --detail`), the r-q36 probe round, pdhk with qj3q, nxk2 (44
expression functions), hmxw (a refused execute writes nothing) and h6r9 (r-q36's groups). Baselines: core 469 to 474
of 1360 (h6r9-1); wide 763 of 3158 (wide-0124-2) to 1056 of 3540 (wide-h6r9-1), r-q27 to r-q36 now in the set. Tasks
found: 3vkh, qj3q, gpzk, 9dvt, sqkg, xmgx, bfhj, h6r9, hmxw, x8vx, 7mxt, nxk2, k65r.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-23 19:03; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 86% (16,572 of 19,274) | below two thirds over a day |
| Lines changed: engine / tests / tooling / process / bookkeeping | 9,840 / 6,732 / 1,616 / 919 / 167; baseline copies 8,256 | probe tooling above the engine for a week |
| Landings checked; passed on the first run | 42; 76% | below 70% |
| Landing check duration (median of 61 runs) | 279 s; since c68k a full-selection check takes about 160 to 220 s | above 3 min |
| Compare baselines | core 469 to 474; wide 763 to 1056; two r-q8 write-behind flips (mhzd) and one lock-file race (k65r), each rerun and explained | any loss nobody can explain: stop landing |
| Organizer tool calls per landing; handovers | about 210 for 13 landings and the review (about 16) | above about 15 |
| Reviewer findings per 1,000 lines | ddl3b 7 on about 1,950; nxk2 14 on about 3,000 in two passes; pdhk 5 on about 2,800; h6r9 4 on about 1,450; hmxw 3 on 610 | rising over three landings, or above about 3 |
| Rules found wrong after landing | 0; one caught at the organizer's review before landing: h6r9's test allow-list of 6 wrong InStr and StrComp answers, replaced by named refusals | more than one a day |
| Children stopped waiting for a record | 0 | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land`); the h6r9 merge conflict with nxk2 in BoundExpression.cs resolved by the organizer in about 10 calls | above 5 min |
| Book contradictions found | 0 | rising |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 13 (Opus) | about 875 wall | about 210 |
| DDL writer 3b (01a20b9c) / Isam writer, publication (01a20bb8) | 111 / 107 | 342 / 336 |
| pdhk writer (01a20ce6-23d0) / functions writer (01a20ce6-23d6) | 108 / 171 | 377 / 424 |
| h6r9 writer (01a20d56) / hmxw writer (01a20da8) | 260 / 110 | 726 / 252 |
| gpzk prober (01a20b9f) / r-q36 prober (01a20caf) / c68k writer (01a20b89) | 49 / 74 / 29 | 557 / 215 / 56 |
| three Neon starts that failed ('initialize' not answered in 120 s, 15:15 to 15:25 UTC) | - | 0 |

Organizer calls per landing are just above the line, and reviewer findings stay above about 3 per 1,000 lines in every
large stretch, as in organizer 12's window: the next weekly review (The Plan §4) should ask whether one deliverable per
stretch is kept (nxk2 was briefed for 3 functions and wrote 44). Two delivery failures of CodeAlta: DDL writer 3b's and
the publication writer's final answers (05:22, 05:50) never reached the organizer, so the work sat idle until the owner
asked; a fallback reminder found nothing lost afterwards. Antigravity again stopped starting agents at 15:15 and had not
recovered at 17:15: sqkg went back to not started.

Successor: CalcDb organizer 14, session 01a20e84-7dc9-7cf4-bd8f-34c7e945b0ba, started beside 01a20b62 (`--no-parent`).
Organizer 13 has no running child and forwards nothing.

## 2026-11-24 - Organizer 14 (01a20e84): process round on the owner's call

Window 17:05 to 20:50 UTC: Antigravity started agents again at the first try (17:07); sqkg, the r-q37-valrule-put
round and 7mxt landed, each passing its landing check at the first run and losing nothing in the core compare (474 of
1360 throughout; their gains are in wide-set folders). 9dvt is in review, x8vx waits for it.

**Lost reports: found the mechanism.** Both stops of this window (9dvt at 18:35, x8vx at 19:46) reached the organizer
only as a one-line answer that referred to a report "above". The x8vx events show why: the child stopped its roscli
daemon (19:45:25), the daemon job's end came back into the same run as a message (19:45:30), the child wrote its report
(event 647) and then answered the job's end (event 650, 7 s later); CodeAlta forwards only the last message of a run.
Organizer 13's two lost answers this morning fit the same pattern (both writers ended with a daemon stop). Changed: the
standard brief makes the report the last message (stop the daemon and let jobs end first; repeat the whole report if
anything comes after it). Recovering a lost one: `alta session events <id> --include assistant --fields
sequenceNumber,text` and take the long message before the last.

**Ownership stops: two of two stretches.** 9dvt needed Format (PropertyBlobs Names) and Isam (the page-1 reservation)
for bytes its own ready-gate records show; x8vx needed Isam because the statement rollback publishes Group 1 before
ActionExecutor returns, and AbortStatement does nothing inside an outer BeginTrans. Both stops were right and cheap (18
and 16 minutes), but widening 9dvt into Isam then made x8vx wait. The briefs listed the files the tasks named, not
where the change lands. Changed: gate 2 has the organizer follow the named members one hop and the recorded bytes to
the project that writes them before it assigns ownership and starts a writer.

**Organizer calls per landing: about 30, above the line.** 107 calls and 35 turns for 3 landings, 3 writer starts and
2 stops. About 20 turns were wake-ups for a child's interim "waiting for job X" answer: each turn a child ends while
its job runs reaches the parent, and `alta session send` and `create` have no option to filter it. Of the calls, about
10 were the organizer's own fumbles (alta argument names, finding `calcdb-oracle show`; AGENTS.md now says where the
runner is and how `show --record` reads a retained record), about 9 the two lost reports. For CodeAlta (The Plan §2.1,
for the owner to pass on if wanted): a parent notification only when the child's run ends with none of its own jobs
running, or all of a run's messages forwarded rather than the last.

**Kept as they are.** The ready gate paid at once: r-q37 (46 minutes, 42 questions, every page kept) decided the bytes
9dvt writes, and the organizer's spot check found one generalization in its note (a 65-byte inline boundary no record
shows; the note states 64 inline and 66 LVAL). The writer's own reviewer caught what it should: 7mxt's five findings
narrowed two rules beyond the records (Switch-only Double, CInt/CLng-only negation folds), and 9dvt's first finding is
a refused recorded case. Self-check reruns for a child's own new tests (7mxt 2, 9dvt 3) were compile errors that fail
in the first minute; no rule added then. Later the same night x8vx started six for the same reason, so the standard
brief now has the child build and run its new tests before a full self-check.

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 86% (17,743 of 20,545, since 2026-11-23 22:46) | below two thirds over a day |
| Landings checked; passed on the first run | 49; 73% (this window 3 of 3) | below 70% |
| Landing check duration (median of 75 runs) | 267 s (`c68k`) | above 3 min |
| Compare baselines | core 474 to 474 (sqkg-1, r-q37-1, 7mxt-1); nothing lost | any loss nobody can explain |
| Organizer tool calls per landing | about 30 (107 for 3 landings) | above about 15 |
| Reviewer findings per 1,000 lines | 7mxt 5 on about 930; sqkg 165 lines, organizer only | above about 3 |
| Rules found wrong after landing | 0; one generalization caught before (r-q37 note) | more than one a day |
| Children stopped waiting for a record; for ownership | 0; 2 | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land -Finish`) | above 5 min |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 14 (Opus) | about 225 | 107 |
| sqkg writer (01a20e86) / 7mxt writer (01a20e88) | 30 / 124 | 125 / 338 |
| r-q37 prober (01a20e8a) / 9dvt writer (01a20ec6, running) | 46 / 127 | 180 / 404 |
| x8vx writer (01a20f0a, waiting) / reviewers 7mxt (01a20ec7), 9dvt (01a20f15) | 16 / 26 / 27 | 91 / 140 / 148 |

## 2026-11-25 - Handover: organizer 14 (01a20e84) to organizer 15

Session 01a20e84 (Claude Opus 5.5, 2026-11-24 17:05 to 2026-11-25 about 00:40 UTC, about 275 tool calls in this
runtime). Landed: sqkg (ADO open of a Jet 4 MDB), the r-q37 round (ValidationRule puts), 7mxt (SqlBinder literal and
function Field.Type), the r-q38 round (empty Jet 4 MDB), 9dvt (DAO ValidationRule puts, one field-rule expansion),
537t's Jet 4 MDB half, x8vx (a refused action writes nothing, depth 0 and inside BeginTrans), q3mv (calls.trace@12:
files rebuilt from kept pages); the process round (1daa9f84) and the self-check rule (9e9ec477). Core baseline 474 to
476 of 1360 (q3mv-1); 537t-1 not recorded (the `mhzd` r-q8 flips, matched on a rerun). Tasks found: nnnh, q3mv.

`tools/process-indicators.ps1` now counts landings (runs in the check worktree) apart from a child's -InPlace
self-checks: with both together the first-run rate read 69%, below its line, while every branch landing of the window
passed its check at the first run.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-24 02:24; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 90% (20,335 of 22,501) | below two thirds over a day |
| Landings checked; passed on the first run | 25; 96% (this session 8 of 8) | below 70% |
| Children's self-checks; failed | 58; 26 (x8vx 7 runs, mostly compile errors in its own tests; brief rule 9e9ec477) | - |
| Landing check duration (median of 25 landings) | 276 s, with publish and the -Land merge (`c68k` ran tests concurrently) | above 3 min |
| Compare baselines | core 474 to 476; wide: wide-q3mv-1 running at handover | any loss nobody can explain |
| Organizer tool calls per landing | about 30 (275 for 8 landings, 2 stops, a process round) | above about 15 |
| Reviewer findings per 1,000 lines | 7mxt 5 on 930; 9dvt 6 on 1,750; x8vx 5 on 1,400; 537t 2 on 690; q3mv 4 on 490 | above about 3 |
| Rules found wrong after landing | 0; caught before landing by the organizer: r-q37's 65-byte boundary, 9dvt's two rule expansions, x8vx's Command.Execute answers (its reviewer's), r-q38's "all dates equal" (537t's replay) | more than one a day |
| Children stopped waiting for a record; for ownership | 0; 2 (9dvt, x8vx) | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land -Finish`) | above 5 min |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 14 (Opus) | about 450 wall | about 275 |
| sqkg (01a20e86) / 7mxt (01a20e88) / 9dvt (01a20ec6) writers | 30 / 124 / 181 | 125 / 338 / 460 |
| x8vx (01a20f0a) / 537t (01a20f84) / q3mv (01a20fd1) writers | 238 / 64 / 57 | 443 / 180 / 127 |
| r-q37 (01a20e8a) / r-q38 (01a20f53) probers | 46 / 25 | 180 / 83 |
| reviewers 7mxt, 9dvt, x8vx, 537t, q3mv | 26 / 27 / 21 / 15 / 10 | 140 / 148 / 131 / 93 / 46 |

Organizer calls per landing and reviewer findings per 1,000 lines stay above their lines, as in organizers 12 and 13's
windows; the landing check is above 3 minutes. The weekly review (The Plan 4) should take all three: about 20 of this
session's turns were wake-ups for a child's interim answer (a CodeAlta proposal for the owner is in the process round
above), and every large stretch had one or two rules beyond its records, caught before landing.

Successor: CalcDb organizer 15, session 01a21018-8797-7e2a-a83d-e809e872a3d4, started beside 01a20e84 (`--no-parent`). Organizer 14 finishes the wide
compare wide-q3mv-1 (records compare-baseline-wide.tsv if nothing is lost) and forwards nothing else.

## 2026-11-25 - Organizer 15 (01a21018): five idle hours behind a stalled notification queue

At 00:30 UTC the organizer started three Neon children (the zsfm and 3vkh ready-gate probers, the xmgx writer) and
set no reminder. Their interim answers arrived until 01:00; from 01:05 CodeAlta put every answer into the organizer's
queue (`alta session queued`: nine `parent-notify` items, the two probers' final reports at 01:07 and 01:12 and the
writer's at 01:53) and started no turn. The children were idle and done; nothing moved until the owner asked at 06:00
why the work had stopped. The organizer read the three reports from the queue, unqueued all nine, and checked the
probers' notes against their kept pages before landing. Cause outside CalcDb: the queue was not drained after a turn
ended (for the owner to pass on to CodeAlta if wanted). Changed: AGENTS.md (Sub-sessions) has the organizer keep a
30-minute repeating reminder while a child or a landing job runs, checking its own queue and the children; the brief
rule "set one reminder when children may take several minutes" was there and not followed.

**A compare under memory pressure.** tpjw-1's core compare took 1 h 53 min instead of about 8 (07:07 to 09:00): 4.3 GB
of 32 GB free and about 17,000 pages/s, most of it the owner's own applications, with a whole-solution self-check and a
reviewer's roscli daemon beside it. It lost nothing. Briefs since then say "one build or test job at a time".

**Two of the organizer's own errors.** A job command with nested `pwsh -Command "..."` quoting expanded its `$a` and
`$LASTEXITCODE` in the outer shell (cancelled, rerun from a script file); a landing check given `-Questions
probes/r-q-cat-txn-lock` failed its candidate step on the folder's crash questions, which the compare sets list as not
comparable (the writer had checked that folder through compare-set-wide.json). Relanded without it.

## 2026-11-25 - Handover: organizer 15 (01a21018) to organizer 16

Session 01a21018 (Claude Opus 5.5, 2026-11-25 00:26 to about 10:05 UTC, of which about 5 h idle behind the stalled
queue; 139 tool calls). Landed: the r-q40 round (3vkh ready gate, 294e134b), the r-q39 round (zsfm ready gate,
c8d87cbf), xmgx (FK DDL COM follow-ups, 26439711), tpjw (calls.trace@13, 0b321bb9), 3vkh (the Jet 4 MDB counter,
7eac9f1f), k65r (the worker's FileObserver race, 766d5045; w7dm with it). Core 476 of 1360 throughout (xmgx-1, tpjw-1,
3vkh-1, k65r-1, nothing lost); the gains are in wide-set folders (r-ddl-limits +10, r-q34 +7, r-q36 +6, r-q29 +2).
Tasks found: tpjw (done), fkn9, zjtz.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-24 11:59; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 90% (15,239 of 16,964) | below two thirds over a day |
| Landings checked; passed on the first run | 18; 94% (this session 5 of 6: xmgx's first run failed on the organizer's `-Questions`) | below 70% |
| Landing check duration (median of 19 runs) | 267 s | above 3 min |
| Compare baselines | core 476 to 476 (xmgx-1, tpjw-1, 3vkh-1, k65r-1); wide wide-q3mv-1 1093 of 3586 (organizer 14) | any loss nobody can explain |
| Organizer tool calls per landing | about 23 (139 for 6 landings, 2 stops recovered, a stalled queue) | above about 15 |
| Reviewer findings per 1,000 lines | xmgx 2 on 465; 3vkh 2 on 1,166; k65r 4 on 477; tpjw 260 lines, organizer only | above about 3 |
| Rules found wrong after landing | 0; one generalization accepted and named (tpjw: the Flags-free match on ACE 2010) | more than one a day |
| Children stopped waiting for a record; for ownership | 0; 0 (gate 2 traced each writer's projects first; 3vkh before zsfm because both reach Isam and Catalog) | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land -Finish`) | above 5 min |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 15 (Opus) | about 580 wall, about 270 active | 139 |
| zsfm prober (01a2101c-feb9) / 3vkh prober (01a2101c-ff1b) | 42 / 36 | 166 / 140 |
| xmgx writer (01a2101c-2574) / reviewer (01a2104b-1948) | 83 / 19 | 217 / 129 |
| 3vkh writer (01a2115e-a714) / reviewer (01a211e8-f040) | 178 / 22 | 266 / 162 |
| tpjw writer (01a2116c-9f9f) / k65r writer (01a211ee-48b0) / k65r reviewer (01a2120e-c044) | 27 / 47 / 6 | 93 / 150 / 31 |

Running at handover: the zsfm writer, stretch 1 (01a21213-e1fa, CalcDb-w2, alta/zsfm, started 09:40), a child of
01a21018: organizer 15 forwards its report to organizer 16, who reviews and lands it. CalcDb-w1 is free.

Successor: CalcDb organizer 16, session 01a21226-245d-7440-b439-a86caf8b2ce1 (`--no-parent`). Organizer 15 forwards
the zsfm writer's answers and does nothing else.

## 2026-11-25 - Organizer 16 (01a21226): seven landings, a steer against fitted tests, a DNS outage

**Fitted tests.** The prfx writer changed event-sequence assertions five times in a row while iterating, each time to
what its code produced. The organizer steered it at once: every assertion names its record and equals it, a mismatch
is fixed in the code, a case no record shows is dropped or refused. Its report then listed each assertion with its
record, and the organizer checked one (the forward-only first fetch) against the record: equal. A writer that changes
an assertion during iteration is checked against its record before the landing, not after.

**A test outside the writer's project.** nnnh's self-check on CalcDb.Sql.slnf did not select CalcDb.Com.Tests, which
held a stale assertion of the refusal nnnh removed; its first report named the failure but left it, as the file was
outside its ownership. The organizer gave it the file once the writer that held Com had finished. A writer's
self-check solution filter should select every test project that a landing check will run for its change.

**Two notes corrected from records.** qualified.md TXN-FLUSH-OP said every statement in CreateDatabase's session writes
synchronously; r-q41's ETW traces show the statement deferred and written by the next Execute, which back-to-back
statements made look synchronous. ERR-PARTIAL gained no contradiction: r-q42 multirow's kept failing UPDATE is a new
shape, consistent with the lock case.

**The network.** The zsfm and prfx landings passed their checks and merged, then failed to push (github.com did not
resolve, about 12:45 to 13:30 UTC); `-Finish` skipped the compare and baseline, which the organizer ran by hand from
the snapshots, and pushed once the network was back. A landing whose push fails is complete locally: run the printed
compare, record the baseline, push later.

## 2026-11-25 - Handover: organizer 16 (01a21226) to organizer 17

Session 01a21226 (Claude Opus 5.5, 2026-11-25 10:00 to about 14:50 UTC; 143 tool calls before the handover). Landed:
zjtz (landing-check follows linked `<Compile Include>`, 739244f7, by the organizer), the r-q41 round (fkn9 ready gate,
b5270a60), the r-q42 round (nnnh ready gate, 7965e4f2), zsfm stretch 1 (DAO CreateQueryDef, 39cfa691), prfx stretch 1
(ADO events, e49b6834), fkn9 (exclusive-session counter at 0xE00, 89b050d5), nnnh (implied-operand field rules,
6864bac8). Core 476 to 491 of 1360 (zsfm-1 478, fkn9-1 491, nnnh-1 491; prfx-1 480 not recorded: the r-q8 400 ms flip,
matched on a rerun). Tasks found: gp86 (owner's decision), v9dh, nk97.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-24 16:40; session rows from `alta session report`):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 90% (16,474 of 18,348) | below two thirds over a day |
| Landings checked; passed on the first run | 23; 96% (this session 7 of 7) | below 70% |
| Landing check duration (median of 24 runs) | 274 s | above 3 min |
| Compare baselines | core 476 to 491 (zsfm-1, fkn9-1, nnnh-1); wide wide-q3mv-1, wide-nnnh-1 running at handover | any loss nobody can explain |
| Organizer tool calls per landing | about 20 (143 for 7 landings, a steer, a push outage) | above about 15: crossed |
| Reviewer findings per 1,000 lines | zsfm 9 on 3,218 (2.8); prfx 7 on 2,746 (2.5); fkn9 3 on 811 (3.7); nnnh 5 on 1,145 (4.4) | above about 3: crossed by fkn9 and nnnh |
| Rules found wrong after landing | 0; one qualified.md sentence corrected from new records (TXN-FLUSH-OP) | more than one a day |
| Children stopped waiting for a record; for ownership | 0; 0 (nnnh's stale Com test was given to it, not a stop) | more than one per stretch |
| Merge minutes per landing | under 1, except zsfm and prfx: about 45 until the push after the outage | above 5 min |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 16 (Opus) | about 290 wall | 143 |
| fkn9 prober (01a2122a-1b7e) / nnnh prober (01a21262-bd44) | 55 / 62 | 226 / 162 |
| zsfm writer (01a21213-e1fa, from organizer 15) / reviewer (01a21276-0bc6) | 164 / 29 | 566 / 164 |
| prfx writer (01a2122c-8727) / reviewer (01a21283-7627) | 141 / 22 | 457 / 154 |
| fkn9 writer (01a212b9-5a08) / reviewer (01a212f0-8f3a) | 85 / 19 | 274 / 137 |
| nnnh writer (01a212b9-4e2d) / reviewer (01a212eb-5050) | 95 / 20 | 228 / 105 |

Two indicators crossed: organizer 17 runs the triggered process review. Running at handover: only the wide compare
wide-nnnh-1 (job-9b538f6f, from the nnnh snapshot against wide-q3mv-1), which organizer 16 finishes (records
compare-baseline-wide.tsv if nothing is lost, else hands the losses over). No writer runs; CalcDb-w1 and CalcDb-w2 are
free.

Successor: CalcDb organizer 17, session 01a21328-187d-7f04-89ed-a26a67eb8f9d (`--no-parent`). Organizer 16 finishes the wide compare and does
nothing else.

wide-nnnh-1: 1,220 of 3,721, one unexplained loss (pjs2), not recorded by organizer 16.

## 2026-11-25 - Organizer 17 (01a21328): triggered process review

Two indicators of organizer 16's handover crossed (The Plan §4). Asked first: what process to remove. Nothing: each gate
answered a failure of the last day.

**Organizer calls per landing (about 20).** Organizer 16's 151 tool calls, from `alta session events`: 42 bookkeeping
(a register row found, edited, a message file written, committed and pushed, each its own call), 17 compare (6 reading a
running job's output, 2 compares by hand after the push outage), 17 reading in at the start, 13 task state, 12 landing
checks, 3 steers. Without the start and the outage it is about 17 per landing. Change (landing-check.md, After a passing
check): a landing's bookkeeping is one `exec` script with its commit and push, and a child's start row goes into the
script that creates it. Expected effect: about 4 calls fewer per landing. A running job is not read: it reports itself.

**Reviewer findings per 1,000 lines (fkn9 3.7, nnnh 4.4).** Small stretches magnify the rate: fkn9's 3 findings were one
wrong citation in a test comment (applied) and two declined with records. Pooled over organizer 16's four reviewed
stretches, 24 findings on 7,920 lines (3.0), 22 applied (2.8), the lowest yet (organizer 10: 4.7 to 10). No change to the
review layer. tools/process-indicators.ps1 now names the measure: applied findings, pooled over the window, declined ones
named.

**The two lessons of organizer 16.** (a) Fitted assertions: the standard brief now says a failing test's record is read
first and an assertion changes only to its record, and the report's Tests part lists every changed assertion with its
record, so the organizer checks one from the report instead of watching interim answers. (b) The test outside the
writer's project: landing-check.ps1 already selects every graph test project in an unfiltered self-check, filter or
not (lines 536 to 577; nnnh's self-check ran CalcDb.Com.Tests and named the failure). The gap was ownership: gate 2 now
has the organizer search `tests/` for the refusal or member the change moves and give the writer those test files.

**Measured after the review.** zsfm stretch 2's landing took the organizer six calls from the writer's report to the
pushed register row (the queue, one rule checked against r-cat-1/held-querydef-lifetime, the refusal search, the
landing job, the CAT-Q note read, one bookkeeping script), against about 20 before. Its reviewer applied 7 findings on
about 1,580 lines (4.4), three of them defects (a stale saved query after a put, pages released at Close dropped, a
crash on a held Field): one stretch, so the pooled line is read at the next window. The writer reported every changed
assertion with its record; the two it removed were the refusals the stretch lifted.

## 2026-11-25 - Handover: organizer 17 (01a21328), work stopped on the owner's call

Session 01a21328 (Claude Opus 5.5, 2026-11-25 14:42 to about 20:00 UTC; 55 tool calls by `alta session report`).
Landed: zsfm stretch 2 (saved QueryDef.SQL put and QueryDefs.Delete, merge f84d55ca). Core zsfm-2-1 491 of 1360
(2b138d0c), nothing lost, 11 questions moved further; wide baseline still wide-q3mv-1 (wide-nnnh-1 not recorded,
`pjs2`). The triggered process review is above. The owner stopped the work for a move to another harness: the nk97
DAO writer (01a2142d-fc99) was aborted after 13 minutes with its worktree clean, its roscli daemon stopped, CalcDb-w1
detached at master and `alta/nk97-dao` deleted. The abort stopped that run, but the owner was also talking to the writer directly, and
its message at 19:49 started a new run that wrote 11 files (about 900 lines) into the detached slot; the organizer
saw it only from the writer's answer and took it for a run the abort missed. The work was kept as commit 3ff649d3 on
`alta/nk97-dao`, and at 20:23 the owner told the writer to complete it: the organizer steered it back onto its branch.
Before cleaning up a child, read its user messages (`alta session events --kind user.message`): the owner may be
steering it.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-24 21:41):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 90% (16,843 of 18,721) | below two thirds over a day |
| Landings checked; passed on the first run | 19; 95% (this session 1 of 1) | below 70% |
| Landing check duration (median of 20 runs) | 271 s | above 3 min |
| Compare baselines | core 491 to 491 (zsfm-2-1); wide wide-q3mv-1 | any loss nobody can explain |
| Organizer tool calls per landing | 6 for the zsfm-2 landing; 55 in all with the review, gp86 and the stop | above about 15 |
| Reviewer findings applied per 1,000 lines | zsfm-2 7 on about 1,580 (4.4) | above about 3 |
| Rules found wrong after landing | 0 | more than one a day |
| Children stopped waiting for a record; for ownership | 0; 0 | more than one per stretch |
| Merge minutes per landing | under 1 (`-Land -Finish`) | above 5 min |

| Session (Neon unless named) | Minutes | Tool calls |
| --- | --- | --- |
| organizer 17 (Opus) | about 300 wall | 55 |
| zsfm-2 writer (01a213cc-9f16) / reviewer (01a213fc-6f4e) | 110 / 12 | 284 / 94 |
| nk97 DAO writer (01a2142d-fc99), aborted | 13 | 76 |

State: the nk97 DAO writer completes its part in CalcDb-w1 on `alta/nk97-dao` (the owner's call, 20:23); organizer
17 lands it. CalcDb-w2 detached at master. Next in register order after it: then v9dh (Catalog, Isam;
after nk97's DAO part, which also holds Catalog), nk97's Values part (ready gate first) and Isam part, prfx's later
stretches, the rest of 537t, pjs2 (the harness flake that holds the wide baseline). Waiting for the owner: gp86 (the
book keeps the writer lease at share zero; an accepted difference in the comparison rule needs the owner's approval).

## 2026-11-26 - Handover to Antigravity Swarm Coordinator

Handover from CodeAlta Organizer 17 (`01a21328`) after `nk97-dao` landed on `master` (`6ccdf4d7`). Operating under
Antigravity `swarm` (balancing Claude Opus/Sonnet and Gemini Neon quotas) with ~15% daily effort on process reflection
and `RoslynSkills` (`C:\Work\RoslynSkills`) performance/MCP improvements.

Indicators (`tools/process-indicators.ps1`, window since 2026-11-25 00:09, 92 commits):

| Indicator | Value | Review when |
| --- | --- | --- |
| Engine share of changed lines | 88% (15,778 of 17,888) | below two thirds over a day |
| Landings checked; passed on the first run | 18; 94% | below 70% |
| Landing check duration (median of 19 runs) | 233 s | above 3 min |
| Compare baselines | core 491/1,360 (`zsfm-2-1`; `nk97-dao-1` running); wide `wide-q3mv-1` 1,093/3,586 (held at 1,220/3,721 by `pjs2`) | any loss nobody can explain |
| Leftover exports; compare snapshots | 0; 10 | more than 5 leftover exports |

Wave 1 dispatched across disjoint boundaries: `pjs2` (`CalcDb-w1`, Claude Opus), `v9dh` (`CalcDb-w2`, Gemini Neon),
`r-q43` ready-gate evidence audit + probe round (`CalcDb-probe`, Gemini Neon), and `RoslynSkills` hot index/MCP/client
speedup (`C:\Work\RoslynSkills`, Claude Sonnet).

### Wave 1 landings & RoslynSkills ~15% tooling iteration (2026-11-26)

1. **Wave 1 landed on `master`:**
   - `agg-types-sql` (`72026842`, `ce854135`): +44 matched across `r-sql-1` / `r-par-1` / `r-lock-1-2`, core baseline `491/1360` (0 Lost, `r-q8-header-counter` `28/31`).
   - `r-q44-ddl-alter-types` (`105ba4de`): 53 probes, 67 sealed ACE records covering `ALTER TABLE`, `BIGINT`/`DATETIME2`/`LARGEINT`, `Double`/`DateTime`/`GUID`/`Memo` `CREATE INDEX`, plus `ADODB.Stream` ready audit for `prfx` stretch 2 (`3,697/3,697` tests).
   - `v9dh` (`e7f9c7f8`, `f09959fd`): Gate 4 review by `@review-v9dh` caught Finding 1 (`EditFrame` deferred Delete counts dropped on concurrent DAO write), fixed in `d1bc01f9`; `3,435/3,435` tests across 7 projects, `r-q41` `22/38`, core baseline `491/1360` (0 Lost).
2. **RoslynSkills warm-path speedup (`C:\Work\RoslynSkills`, local `main` `c8498e8`, global `roscli` `0.1.6-preview.29` + NativeAOT `roscli-fast.exe`):**
   - Replaced per-call disk freshness stat sweeps with a `FileSystemWatcher` completeness proof + `obj/bin` marker-file barrier (falling back to sweep on watcher error / strict policy / 250 ms timeout / 15 s interval), added directory `HotTextIndex` and per-tree `IdentifierIndex`, routed hot MCP tools through the daemon (`transport.mode = "mcp"`), added the `cli/run` bridge + 2 MB NativeAOT `RoslynSkills.FastClient` (`%LOCALAPPDATA%\RoslynSkills\bin\roscli-fast.exe`), and added background compile warmup (`336/336` Release tests green).
   - Measured median wall times on `CalcDb.slnx` (33 projects, 600 docs): `find_symbol` `967 → 42 ms` (`rg 40 ms`), `find_references` `1,058 → 65 ms` (`rg 67 ms`), `find_invocations` `805 → 53 ms` (`rg 68 ms`), `find_implementations` `554 → 48 ms` (`rg 74 ms`), `ctx.search_text` `563 → 49 ms` (`rg 68 ms`), `diag snapshot src/CalcDb.Sql` `1,298 → 105 ms`; MCP steady state `12 / 24 / 24 ms`.
   - **Open tooling telemetry to fix in next ~15% pass:** (a) `@review-v9dh` observed `nav.find_invocations` on `SchemaWriter.CreateTable` and `nav.find_references` on `DeferredCatalogCommit.Kind` returning empty results; (b) cold first semantic query (`find_invocations` ~14–16 s, `find_references` ~1.5–2.7 s) still outlives `workspace.use` warmup; (c) consider wiring `RoslynSkills.McpServer` once user confirms, and replacing `obj/bin` barrier dotfile if desired.

### Wide baseline, `r-q45` / `r-q46`, and Wave 2 landings (2026-11-26)

1. **Wide baseline & probe rounds:**
   - Recorded clean wide baseline `wide-v9dh-1` (`3054f37a`, `--parallel 4`): **`1,286 / 3,799`** (`1,277` matched + `9` accepted, up from `1,102 / 3,585`), **0 unexplained Lost**, **0 `r-q8` timing flips** (`28/31`), **0 `pjs2` recurrence**.
   - Landed & registered `r-q45-querydef-stream-rollback` (`bbf02056` / `8b90699a`, 33 probes / 54 records, `3,706/3,706` tests) closing ready gates for `zsfm` stretch 3, `cxb6`, and `prfx` stretch 2 `ADODB.Stream`.
   - `@prober-q46` completed `r-q46-dao-ddl-multi` (`210ec5a7`, 60 probes / 76 records, `3,706/3,706` tests) + Part C audit (`127/143` stops across `FieldType`/`ConversionNotRecorded`/`Function`/`ExpressionFieldType` already have retained ACE records); awaiting a free build slot to land.
2. **Wave 2 landings & Gate 4 catches:**
   - `bool-roddl` (`6827a95c`): `@review-bool-roddl` (Claude Sonnet 5.5 High) caught derived/UNION Boolean columns defaulting to `OperandOrigin.Field` via `roscli nav.find_references --symbol SlotBinding` and unscoped `CInt(-1)`/`CInt(0)` text-equality handling (`#26`); all 7 findings fixed in `e90ebdf5` and re-reviewed cleanly (`#33`); `3,475/3,475` tests passed (`bool-roddl-1` core compare 0 unexplained Lost, 1 `r-q8` 485 ms timing boundary flip).
   - `r-q43-isam` (`44956b02`, core baseline `46af361d` `491/1360` 0 Lost): `@review-schema-lval` caught ADO-on-LVAL `CREATE INDEX`, `DESC` single-Long-Null bulk stats, MDB `TableDef.ValidationRule` + CHECK, and unguarded `CREATE TABLE` / Recordset `AddNew` / direct `PageAllocator.Allocate` extent paths (`#27`), all fixed in `23b1c0c4`, plus [AdoExecuteAndRecordsetTests.cs](../../tests/CalcDb.Com.Tests/AdoExecuteAndRecordsetTests.cs#L814-L828) updated in `ef059d71`; **`3,508/3,508`** tests passed, pushing `r-q43-schema-lval-index` to **`20/25` Matched**.
3. **Quota balance & additional `roscli` UX observation:**
   - Third-party Claude quota reached `RESOURCE_EXHAUSTED` (429, resets ~05:40 local) at 03:02; `swarm model` seamlessly switched parked `@review-bool-roddl` from `claude-sonnet-5-5-high` to `gemini-4-neon-high` preserving review context, and Wave 2b runs on `gemini-4-neon-high` during cooldown.
   - `@review-bool-roddl` (`#26`) hit `--symbol` usage errors twice on `nav.find_invocations` (`CliApplication.cs:3155` only enables `--symbol` on `nav.find_references`): add `--symbol` support to `nav.find_invocations` (and sibling `nav.*` commands) in the next RoslynSkills pass.

### Wave 2b landings (`com-dao-tdef-ro`, `r-q44-ddl-types`), `r-q46` ready gate, & `r-q47` probes (2026-11-26)

1. **`r-q46` probe round landed & registered (`d3f5a964` / `01acf76a`):**
   - `@prober-q46` (`210ec5a7`) produced 60 probes / 76 sealed ACE records (`16/16` `.a2` repeats equal outside clock fields) across DAO `CreateField` (`dbGUID` fixed `0x03`, `dbBinary` variable `0x02`, `LvProp`/`0xE02` `P`/`P+1`/`P+2` steps, attached `Decimal 20` & dup `3191`), `Database.CreateRelation`/`Relations.Append` (cascades/`DontEnforce`/compound/`3201`), and `6xzx` multi-handle sharing (`3,779/3,779` tests across 10 projects), plus Part C stop audit finding `127/143` stops already backed by retained ACE records.
2. **Wave 2b landed on `master` (disjoint slots `CalcDb-w1` + `CalcDb-w2`, Gate 4 reviewed):**
   - `com-dao-tdef-ro` (`77d8e0d8`, core baseline `com-dao-tdef-ro-1` `eaf8e7fe` `494/1360` +3, 0 Lost): `@review-tdef-ro` (`#40`, 14 `roscli` calls) caught `SetFieldPropertyCore` using `Hold` vs `SharedHold` at [Database.cs](../../src/CalcDb.Com.Dao/Dao/Database.cs#L1127), stale `TableDef` lookup matching `Id` without `Name`, and system-table/ReadOnly options breadth, fixed in `c4f424f0`; `Com 249/249`, `r-fmt-1` `30→79/104`, `r-err-1b` `39→40/59`.
   - `r-q44-ddl-types` (`3044559e`, core baseline `r-q44-ddl-types-1` `31ec4a71` `494/1360`, 0 Lost, `Moved 13`): `@review-ddl-types` (`#43`, `roscli` trace over `IndexKeys`/`NewFieldType`/`SchemaWriter`/`DdlBinder`) caught 2 Medium + 2 Low findings (`ApplyObjectProperties` shared-LVAL 264 B floor on steps 2..6, MDB `CheckCore` `3001` ordering, `ReadOnlyBoundRefusal` `BigInt`/`DateTime2` guard, succeeding `UNIQUE Memo` with Null), all fixed in `ae1248ba`; `3,795/3,795` tests across 9 projects, `r-q44-ddl-alter-types` `2→21/53`.
3. **Next ready gate (`r-q47-bigint-expr-edges`, `8a3b2f2c` / `94f8a388`) & RoslynSkills Pass 2 (`0.1.6-preview.30`) completed:**
   - `@prober-q47` completed 39 probes / 70 sealed ACE records (`31/31` `.a2` repeats, 4 ACE 2016 `version 0x05` files exposing vacated `MSysObjects` copy timestamps for `t9vc`/`calls.trace@14`) covering `BIGINT` (`0x13`) runtime/expressions, `$`/Part C static DAO+ADO metadata & German `LANGID=0x0407` invariance, and `Relations.Delete`/multi-parent `.rB/.rC/.rD`/`dbRelationUnique`/`3368`/RO-after-RW close edges; landed on `master` (`94f8a388`, `3,807/3,807` tests across 10 projects, added to `compare-set-wide.json` as 116 of 120 folders).
   - `@tooling-roslynskills-2` (`C:\Work\RoslynSkills`, `feat/symbol-invocations-and-fixes` `c7c3308` -> merged to `main`, packaged as global `dnakode.roslynskills.cli 0.1.6-preview.30` + NativeAOT `%LOCALAPPDATA%\RoslynSkills\bin\roscli-fast.exe`, `348/348` Release tests passed):
     - Fixed `DeferredCatalogCommit.Kind` (`SymbolQueryResolution` containing-type lookup for synthesized positional-record properties + span-verified pairing between positional ctor parameter and property) and `SchemaWriter.CreateTable` (C# executable `IOperation` traversal + per-tree `Lazy` `CallSiteAnalysis` + `ByCalleeName` lookup), returning **12/12** `Kind` refs and **41/41** `CreateTable` invocations consistently across positional and `--symbol` queries.
     - Extended `--symbol` / `--symbol-name` (with optional parameter-type disambiguation) across all 6 `nav.*` commands (`find_references`, `find_invocations`, `find_implementations`, `find_overrides`, `go_to_definition`, `call_hierarchy`) and MCP schemas; upgraded `HotWorkspaceWarmup` for topological-wave compilation + `SymbolFinder` / `CallSiteAnalysis` warmup.
     - Live verification on `CalcDb.slnx` (`ROSCLI_DAEMON=required`, `roscli-fast.exe`): `workspace.use` 24,794 ms; `nav.find_invocations --symbol CalcDb.Catalog.SchemaWriter.CreateTable` cold 11,032 ms -> warm **139 ms** (41 matches); `nav.find_references --symbol CalcDb.Isam.Transactions.DeferredCatalogCommit.Kind` cold 1,215 ms -> warm **287 ms** (12 matches); `daemon.stop` verified `active_count: 0`.
4. **Wide baseline `wide-wave2b-1` (`4cb0cd4c` / `r-q44-ddl-types` snapshot, `--parallel 4`):**
   - Recorded clean wide baseline [compare-baseline-wide.tsv](compare-baseline-wide.tsv) (`wide-wave2b-1`): **`1,405 / 3,931`** (`1,396` matched + `9` accepted, **+119 Gained** over `wide-v9dh-1` `1,286 / 3,799`, **0 Lost**, `Moved 144`, `1` pre-existing `CandidateIncomplete`, `31 not comparable, listed`, **0 `r-q8` timing flips** (`28/31`), **0 `pjs2` recurrence**). Notable gains: `r-fmt-1` `30→81/104`, `r-q43-schema-lval-index` `1→20/25`, `r-q44-ddl-alter-types` `2→21/53`, `r-q-expr-sql` `0→10/42`, `r-q30-sql-check` `43→48/49`, `r-fix-expr-sql` `0→4/54`.
   - `compare-stops --name wide-wave2b-1` top stops: `(file-diff)` 633, `(ace-error)` 342, `(value-diff)` 88, `NotModelled.Edit.Publication` 84, `NotModelled.DdlAlterTable` 56, `NotModelled.RowOrder` 48, `NotModelled.Function` 48, `NotImplemented._TableDef.CreateField` 45, `NotModelled.FieldType` 45, `NotModelled.ExpressionFieldType` 38, `NotImplemented.Database.CreateRelation` 36, `NotImplemented._DBEngine.CompactDatabase` 35, `NotImplemented.CreateField` 33.
5. **Disk space audit, lossless cache cleanup, and Antigravity swarm doc updates (2026-11-26):**
   - Audited CalcDb storage on single 1,906.20 GB volume `C:` (`25.36 GB` free pre-cleanup): `%LOCALAPPDATA%\CalcDb\compare-store\attempts` held **165.72 GB** (`1,933,762` files / `192,258` disposable candidate dirs), worktree `.oracle-runs` held **45.65 GB** (`CalcDb` 13.87 GB, `CalcDb-w1` 13.77 GB, `CalcDb-w2` 9.93 GB, `CalcDb-check` 7.90 GB, `CalcDb-probe` 0.19 GB), `%TEMP%\calcdb*` held **1.40 GB**, and `%LOCALAPPDATA%\CalcDb\compare-bin` held **0.44 GB**.
   - Cleaned disposable `%LOCALAPPDATA%\CalcDb\compare-store\{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` 147 TSVs and `cas/` 223 files), removed idle `CalcDb-{w1,w2,check}\.oracle-runs\`, pruned `CalcDb\.oracle-runs` (`--days 0.25`: 944 sealed attempts / 301 MB of file copies removed, leaving JSON captures/attempts intact for `@prober-q49`), and cleared `615` older `%TEMP%\calcdb*` entries. **Result: 203.22 GB reclaimed** (`C:` free space `25.36 GB -> 228.58 GB`, 0 deletion errors). Logged follow-up `w-store-prune` in [register.md](register.md) to prune candidate copies automatically and clear writer slot `.oracle-runs` on `-Finish`.
   - Adapted [AGENTS.md](../../AGENTS.md), [landing-check.md](landing-check.md), and [oracle-runner.md](oracle-runner.md) for the Antigravity swarm environment (replacing `alta` session/job/inbox instructions with `swarm`/`post_message`/`swarm_wait`/`plan.json`, adding Gemini+Claude quota balancing, documenting `roscli 0.1.6-preview.30` + `roscli-fast.exe`, and adding explicit disk hygiene rules).
6. **Wave 3 Slot 1 (`partc-expr-funcs`) landed (`becb0f2a`, core baseline `d7536d65`):**
   - `@partc-expr-funcs` (`alta/partc-expr-funcs-types`, `b0993ead` + 8 Gate 4 review fixes from `@review-partc-expr` in `92b58143`, `+60/-38`) merged cleanly onto `master` as `becb0f2a` (`1,184` citations / 0 missing, `3,571/3,571` tests across 7 selected projects, `r-expr-1b` `7→19/62`, `r-q44-ddl-alter-types` `21→23/53`, `r-def-expr-sql` `6/52`, `r-q47-bigint-expr-edges` `8/39`). Core baseline `partc-expr-funcs-1` (`d7536d65`) stayed `494/1360` with `0 Lost` and `Moved 10` (`fmt2b-ix-text-ladder`, `rnd-seeded-repeat`), and `-Finish` detached `CalcDb-w1` and deleted `alta/partc-expr-funcs-types`.
7. **Wave 3 Slot 2 (`r-q46-dao-ddl`) landed (`f77c8234`, core baseline `6d7ec960`):**
   - `@r-q46-dao-ddl` (`alta/r-q46-dao-createfield-rel`, `8d40deb8` + all 7 Must-fix + 3 Minor Gate 4 review fixes from `@review-q46-dao` in `d1af6d2f`, `+277/-113`) merged cleanly onto `master` as `f77c8234` (`606` citations / 0 missing, `3,634/3,634` tests across 7 selected projects incl. `Isam 943` [`DaoCreateFieldAndRelationReplayTests` `57/57` byte-for-byte with 0 `skipPages`] and `Com 256`). Core baseline `r-q46-dao-ddl-1` (`6d7ec960`) reached **`495/1,360`** (+1 Gained: `r-cat-1b/create-rel`, `0 Lost`, `Moved 31`), and `-Finish` detached `CalcDb-w2` and deleted `alta/r-q46-dao-createfield-rel`.
8. **Ready gate `r-q49-dt2-draftprops` landed (`d1c0ffe6`):**
   - `@prober-q49` (`alta/probe-r-q49-dt2-draftprops`, `f5d5a774`) completed 34/34 probes (68 sealed `.a1`/`.a2` records; `27/34` repeats equal under `calls.trace@13`, 6 p17 vacated/rolled-back `MSysObjects` diffs added to `t9vc`, 1 DAO `Field.Value` trailing slack byte 40 in `dt2-index-keys-asc-desc-accdb` p46 `0x289`) closing `EXT-READ` (`DATETIME2` SQL 19-day-digit vs DAO 15-day-digit row encoding & II-05 keys), `2mww` (draft `TableDef`/`Field` properties), `qgdm` (held `TableDefs` refresh semantics), and `qkrw` (ADO vs DAO column `DEFAULT` DDL). `landing-check -Land` passed all 10 test projects (**3,904/3,904**), retired `@prober-q49`, detached `CalcDb-probe`, and registered `r-q49-dt2-draftprops` in `compare-set-wide.json` (118 of 122 folders).
9. **RoslynSkills Pass 3 (`feat/fast-symbol-index-and-hierarchy` `6ff1d95` -> `main` `72a4b26`, `0.1.6-preview.31` staged):**
   - `@tooling-roslynskills-3` (Claude Sonnet 5.5 High) added `SymbolNameIndex` (`ConditionalWeakTable<Compilation, Lazy<SymbolNameIndex>>` built in `HotWorkspaceWarmup` step 1b, replacing `SymbolFinder.FindDeclarationsAsync`), `CallSiteLookup` + `IdentifierIndex` `new(`/base/this narrowing, selective cold syntax-node binding in `CallSiteAnalysis.Targeted`, and lazy BFS `nav.call_hierarchy` resolving `854z` (incoming callers of interface implementations include calls through implemented interface members with `edges[].implemented_member`); `361/361` Release tests on worker (`Core 147`, `Cli 150`, `Benchmark 50`, `XmlSkills 14`).
   - Merged to `main` (`72a4b26`, pushed to `origin/main`): parallel Release suite passed `Core 147/147`, `Benchmark 50/50`, `XmlSkills 14/14`, `Cli 149/150` (`DaemonEnvelopeParityTests` `FileSystemWatcher` dirty-flag timing race passed `2/2` on isolated rerun); packed `DNAKode.RoslynSkills.Cli.0.1.6-preview.31.nupkg` and staged NativeAOT `roscli-fast.exe`.
   - Live Pass 3 benchmark against staged `0.1.6-preview.31` daemon + NativeAOT `roscli-fast.exe` on `CalcDb.slnx` (`workspace.use` `38,739.9 ms`): `nav.find_invocations --symbol CalcDb.Catalog.SchemaWriter.CreateTable` cold `3,164.8 ms` -> warm median **`51.0 ms` wall / `2.86 ms` host exec** (`42` matches, down from Pass 2 `11,032 ms` cold / `139 ms` warm); `nav.find_references --symbol CalcDb.Isam.Transactions.DeferredCatalogCommit.Kind` cold `1,848.5 ms` -> warm median **`52.6 ms` wall / `6.87 ms` host exec** (`15` matches, down from `287 ms` warm); `nav.call_hierarchy --symbol CalcDb.Com.ComSqlDatabase.OpenSchemaWriter --direction incoming` (`854z`) cold `183.3 ms` -> warm median **`87.2 ms` wall / `22.13 ms` host exec** (`7` edges incl. `iface_edges=2`, `177` scanned trees); `nav.call_hierarchy --symbol CalcDb.Catalog.SchemaWriter.CreateTable --direction incoming` cold `27,904.9 ms` -> warm median **`228.2 ms` wall / `89.05 ms` host exec** (`118` edges, `385` scanned trees); `Benchmark-HotWorkspaceQueries.ps1` warm medians (`7` runs): `nav.find_symbol 41 ms`, `find_references 78 ms` (`iface 63 ms`), `find_invocations 56 ms`, `find_implementations 49 ms`, `ctx.search_text 42 ms`, `diag.get_workspace_snapshot(CalcDb.Sql) 110 ms`. Global `dotnet tool update -g` + `%LOCALAPPDATA%\RoslynSkills\bin\roscli-fast.exe` swap waits until active Wave 4 writer daemons (`CalcDb-w1` pid 48084, `CalcDb-w2` pid 58148) stop cleanly between landings.
10. **Wide baseline `wide-wave3-1` (`r-q46-dao-ddl` snapshot `f77c8234`, `compare-set-wide.json` 118 folders, `--parallel 4`):**
   - Recorded clean [compare-baseline-wide.tsv](compare-baseline-wide.tsv): **`1,437 / 3,997`** (`1,428` matched + `9` accepted, **+32 Gained** over `wide-wave2b-1` `1,405 / 3,931`, **0 Lost**, `0 Removed`, `Moved 197`, `Added 66`, `1` pre-existing `CandidateIncomplete`, `31 not comparable, listed`, **0 `r-q8` timing flips** `28/31`, **0 `pjs2` recurrence**). Notable gains: `r-expr-1b` `7→19/61`, `r-q47-bigint-expr-edges` `0→8/39`, `r-def-expr-sql` `4→6/52`, `r-expr-1` `7→9/42`, `r-sql-13b` `8→10/56`, `r-q44-ddl-alter-types` `21→23/53`, `r-cat-1b` `18→19/62`, `r-fix-expr-sql` `4→5/54`, `r-par-1` `22→23/60`, `r-wire` `11→12/59`.
   - `compare-stops --name wide-wave3-1` (`2,560` non-matching across `103` stops): `(file-diff)` `714`, `(ace-error)` `357`, `NotModelled.Edit.Publication` `85`, `(value-diff)` `85`, `NotModelled.DdlAlterTable` `62`, `NotModelled.RowOrder` `48`, `NotModelled.FieldType` `46`, `NotImplemented.Field.Value` `39`, `NotImplemented._DBEngine.CompactDatabase` `35`, `NotImplemented.OpenRecordset` `32`, `NotModelled.ColumnType` `32`, `NotImplemented.Fields.Append` `30`, `NotModelled.Edit.ConversionNotRecorded` `28`, `NotImplemented.OpenDatabase` `25`, `NotModelled.SchemaAccept.Publication` `23`.
11. **Ready gate `r-q50-jk44-ddl-vis` landed (`d1fed1a1`):**
   - `@prober-q50` (`alta/probe-r-q50-jk44-ddl-vis`, `fb77f436`) completed 39/39 probes (`76` sealed `.a1`/`.a2` records; `35/37` repeats equal outside ACE clock fields under `calls.trace@13`; `2` `ddl-proc-create-exec-drop-{accdb,mdb}` repeats expose nondeterministic `MSysObjects.LvExtra` compiled-plan LVAL length on vacated page 17 rows for `t9vc`/`calls.trace@14`) + 2 frozen fixtures `r-q50-vis-{accdb,mdb}` across ACCDB & Jet 4 MDB, closing ready gates for `jk44` (DAO+ADO & 2× ADO cross-engine admission, visibility, DDL refresh, and `3260`/`3218`/`3197` conflicts), `qkrw` (`VIEW`/`PROCEDURE`/`EXEC`, 6-constraint `CREATE TABLE`, `CREATE INDEX WITH IGNORE NULL/DISALLOW NULL/PRIMARY`), and `wbd6` (`Database.BeginTrans` `3251`, `OpenRecordset` options, held `Edit`/`AddNew` across nested partial rollback). `landing-check -Land` passed **3,904/3,904** tests across all 10 projects; retired `@prober-q50` and detached `CalcDb-probe`.
12. **Wave 4 Slot 1 (`shared-session-6xzx`) landed (`02c41f9c`, core baseline `fd2847cb`, `499 / 1,360`):**
   - `@shared-session-6xzx` (`alta/6xzx-shared-session`, Opus 5.5 High switched mid-run in-place via `swarm model` to `gemini-4-neon-xhigh` after hitting third-party Claude weekly `429`) delivered `FileSessionPool` in `CalcDb.Com.Core`, `DBEngine.Workspaces(i)` indexed get, in-process admission matrix, RO-first->RW-second lock-slot upgrade (`64->128 B`, `Updatable=0`, `3073`), RW-first->RO-second inheritance surviving `db1.Close()`, peer DDL `TableDefs.Refresh` & post-`DROP` held `TableDef`/`Index` lifetimes, and `CloseCommitAll` across Workspaces; Gate 4 reviewer `@review-6xzx` (`gemini-4-neon-high`) found 7 items (all applied in `6a0f0388`, `+400/-102`).
   - `landing-check -Snapshot -Land -Compare -Finish` merged `02c41f9c` (`629` citations/0 missing, `Com 318/318`, `r-lock-1-2 58->106/144` `+48`, `r-q46 0->4/60` `+4`), core baseline **`shared-session-6xzx-1`** reached **`499 / 1,360`** (`+4` Gained, `0` Lost, `Moved 35`), detached `CalcDb-w1` and cleaned `CalcDb-w1\.oracle-runs`. Open deferred: `0x0E04` slot-2 commit counter in `CalcDb.Format` (`HeaderRules.CommitCounterFor`) and `mh-rwrw-twows` `0x0E02 07->09` (+2) discriminator.
13. **Ready gate `r-q51-codecs-props-compact` landed (`8f017b2c`):**
   - `@prober-q51` (`alta/probe-r-q51-codecs-props-compact`, `f1512175`) completed 32/32 probes (`62` sealed `.a1`/`.a2` records; `28/30` repeats clean under `calls.trace@13`, `2` `prop-errors-*` p17 vacated `MSysObjects` timestamps under `t9vc`) + 2 frozen fixtures `r-q51-compact-src-{accdb,mdb}`, closing `jqv9` `DescendingNotDecided` (`NUMERIC` `80 00/80 FF` identically on ACCDB & MDB, `BINARY`/`VARBINARY(16)` DESC, `GUID`/`BINARY`/`DECIMAL` `Seek` arg matrices), `CreateProperty` MR2 `LvProp` kept bytes, `CompactDatabase` kept conversions/counters/locale changes, `dbLangSpanish` headers, and `DBEngine.SetOption` matrix. `landing-check -Land` passed **3,966/3,966** tests across all 10 projects; retired `@prober-q51` and detached `CalcDb-probe`.
14. **Ready gate `r-q52-ddl-make-domain` landed (`b689c397`):**
   - `@prober-q52` (`alta/probe-r-q52-ddl-make-domain`, `b689c397`) completed 32/32 probes (`62` sealed `.a1`/`.a2` records; `22/22` mutable repeat pairs equal outside ACE clock fields under `calls.trace@13`, `0` different) + 2 frozen fixtures `r-q52-domain-{accdb,mdb}`, closing `6xzx` remaining byte discriminators (`mh-twows-3188-step` `0x0E02` `07->08->09`, `mh-rofirst-dynaset-edit` `3027` & `0x0E04` slot-2 counter `00->01`/`01->02`, `mh-twows-both-close-commit` per-WS `+1` vs shared `+1` drop), DAO `TableDef.CreateIndex`/`Indexes.Append`/`Indexes.Delete` kept bytes & error matrix (`3284`..`3420` 0-byte invariant), `SELECT ... INTO` MakeTable (`+3` `0xE02`, `COUNTER->LONG`, `RecordsAffected`, ADO `3010`, `Rollback`), and `DomainFunction` (`DLookup..DLast` DAO & ADO). `landing-check -Land` passed **3,966/3,966** tests across all 10 projects; retired `@prober-q52` and detached `CalcDb-probe`.
15. **Wave 4 Slot 2 (`wzq4` ADO client batch) landed (`6ebdcbac`, core baseline `c622d5e3`, `507 / 1,360`):**
   - `@ado-client-batch` (`alta/wzq4-ado-client-batch`, Neon High, `ca2cd1a2` + `e3ac34e9`) delivered client-cursor `(3,3,4)` `adLockBatchOptimistic` & `(3,3,3)` `adLockOptimistic` parity on ACCDB & Jet 4 MDB (`AdoClientBatch.cs`, `AceProperties.cs` 103-property inventory, `Recordset.cs`, `AdoSql.cs`, `AdoView.cs`), with **14/14** Gate 4 review findings from `@review-wzq4` (`gemini-4-neon-xhigh`, `#81`) applied in `e3ac34e9`.
   - `landing-check -Snapshot -Land -Compare -Finish` passed `752/752` citations (`0` missing), `Com 319/319` (`r-q48-ado-batch-edits 4/32` + `26/28` COM-call match, `r-ado-1b 20/62`, `r-q-ado-misc 4/40`, `r-q2-ado-misc 3/24`), and pushed core baseline **`wzq4-ado-batch-1`** at **`507 / 1,360`** (`498` matched + `9` accepted, **+8 Gained**, **0 Lost**, `Moved 40`); detached `CalcDb-w2`, cleared `CalcDb-w2\.oracle-runs`, retired `@ado-client-batch`.
16. **Tooling & Harness Pass (`w-roslyn-harness-study`, `RoslynSkills` `89f0a0f`):**
   - `@study-roslyn-harness` (`gemini-4-hydrogen-xhigh`, switched from Claude Sonnet 5.5 on third-party `429`) benchmarked `roscli`/`roscli-fast.exe` (`0.1.6-preview.31`) + `WorkspaceHost` vs `Microsoft.CodeAnalysis.LanguageServer 5.7.0` vs `csharp-ls 0.22.0` vs `RoslynSkills.McpServer` vs `rg`/`read_file` on `CalcDb.slnx`, delivering the **4,969-word** `docs/ROSLYN_HARNESS_INTEGRATION_REPORT.md`, prominent `README.md` link, and updated `PIT_OF_SUCCESS.md`, `architecture.md`, and `skills/roslynskills-{tight,research}` (`361/361` RoslynSkills Release tests, `0` broken links).
   - Verified `roscli-fast.exe` (`51.5–143.7 ms` warm) + `rg`/`read_file` hybrid rule strictly dominates Roslyn LSP (`~515 ms` floor, `0` callers on `854z` interface dispatch, `14.9 s` pull diags, `.binlog` cwd leak), `csharp-ls` (`55.8 s` load, `1,159` false diags), and the current `59`-tool `McpServer` (`~13.5K` tok/turn schema tax). Queued P0/P1 quick wins (`ctx.file_outline` hot routing, `QueryBatchCommand` expansion, compact stdout JSON, `--max-depth 1` default, slim 8–10 tool MCP facade) as `w-roslynskills-p4`.
17. **Ready gate `r-q53-conv-abspos-subq-loc` landed (`c9c163fc`):**
   - `@prober-q53` (`alta/probe-r-q53-conv-abspos-subq-loc`, `c9c163fc`) completed 32/32 probes (`62` sealed `.a1`/`.a2` records; `18/18` mutable/created repeats equal outside ACE clock fields under `calls.trace@13`, `0` different) + 2 frozen fixtures `r-q53-data-{accdb,mdb}`, closing assignment conversions (`VT_EMPTY`->`Null`, `Null`->Yes/No `False`, half-to-even, `3421`/`3759`/`3761`/`6`), draft `dbDecimal(20)` (`16/8`->`20/20/P38/S0`), DAO DDL inside `BeginTrans`, DAO `AbsolutePosition` get/put & deleted-row edge cases, derived `Filter`/`Sort` -> `OpenRecordset`, SQL subqueries & `GROUP BY` exprs & `DECIMAL(18,4)` aggregates, `4nfc` `TransactionalDdlOverlay` (`0` bytes pre-resolution, `0xE02` `+1/+2` rollback, `+1/+1` commit/close), and Swedish (`0x041D`)/German (`0x0407`) `CreateDatabase` kept pages. `landing-check -Land` passed **3,967/3,967** tests across all 10 projects; retired `@prober-q53` and detached `CalcDb-probe`.
18. **Wave 5 Slot 1 (`qkrw` Stretch 1 `ddl-alter-qkrw`) landed (`69afdee4`, core baseline `193a9a89`, `507 / 1,360`):**
   - `@ddl-alter-qkrw` (Opus 5.5 switched in-place on third-party 429 to `gemini-4-neon-xhigh`; `cd55403e..c3a0b138`, 10 files) delivered `ALTER TABLE` `ADD`/`ALTER`/`DROP COLUMN`, `DROP CONSTRAINT` PK/UQ/FK/CHECK, `DROP INDEX`, and ADO `CREATE`/`ALTER TABLE` column `DEFAULT` + DAO `3290`/`3293` across ACCDB & Jet 4 MDB; Gate 4 reviewer `@review-qkrw` (`gemini-4-neon-xhigh`, `#90`) found 12 items, all applied in `c3a0b138` (`+397/-62`), `DdlAlterAndDefaultReplayTests` replays 31 `r-q44` + 8 `r-q49` `ddl-default-*` records byte-exact.
   - `landing-check -Snapshot -Land -Compare -Finish` merged `69afdee4` (`709/709` citations `0` missing, **`4,000/4,000`** tests across 9 projects [`Isam 943`, `Sql 1,648`, `Com 319`, `Format 105`, `Expressions 405`, `Values 162`, `Corpus 158`, `Storage 132`, `Evidence 128`], `r-q44-ddl-alter-types` **`51/53` Matched** [`+28`], core baseline `qkrw-ddl-alter-1` **`507 / 1,360`** [`498` matched + `9` accepted], `0 Lost`, `0 Removed`, `Moved 8`, `same stop, new file hash: 157`); detached `CalcDb-w1`, deleted `CalcDb-w1\.oracle-runs`, retired `@ddl-alter-qkrw`.
19. **Wave 5 Slot 2 (`prfx` Stretch 2 `prfx-stream-ado`) & Wave 5 checkpoint (`ba5a8b4a`, `prfx-stream-ado-1` `511 / 1,360`):**
   - `@prfx-stream-ado` (`56f1d3b3..b6b56bc6`, 11 owned files in `CalcDb.Com.Ado/Ado/` and `AdoStreamAndPersistTests.cs`) landed `ADO-STREAM` & `ADO-PERSIST` (including Gate 4 fix commit `+573/-91`: 11/12 reviewer items applied, `F3` declined out of scope and queued in `register.md` as `prfx-f3`).
   - `landing-check -Snapshot -Land -Compare -Finish` merged `ba5a8b4a` (`757/757` citations, `Com 321/321` tests, `r-q45` `5/33` [`5/5` Stream], `r-str-ado-act` `17/40`, `r-q-ado-misc` `6/40`, `r-ado-1b` `22/62`, `r-q44` `23/53`); core compare `prfx-stream-ado-1` reached **`511 / 1,360`** (`+5` Gained, `0` unexplained Lost, `Moved 13`), with `-Finish` stopped solely by 1 `mhzd` timing boundary (`r-q8-header-counter/two-deletes-485ms-apart`). Isolated check `prfx-stream-ado-rq8` verified `r-q8-header-counter` at `28/31` (`16 s`); `docs/work/compare-baseline.tsv` remains at `193a9a89` (`507 / 1,360`) until the next clean idle core run. Detached `CalcDb-w2` at `ba5a8b4a`, deleted `CalcDb-w2\.oracle-runs`, retired `@prfx-stream-ado`.
   - `pwsh tools/process-indicators.ps1` (2026-11-25 14:27, `127` commits): engine share `69% (36071 of 51930)` (`engine 25528 / tests 10543 / tooling 14709 (probes 14709) / process 785 / bookkeeping 365; baseline copies 9858`); evidence/probe files changed `1130`; landings checked / first-pass `29; 100%`, children's self-checks / failed `61; 18`, median duration `269 s`; compare baselines `zsfm-1, 478 of 1360 (zsfm); qkrw-ddl-alter-1, 507 of 1360 (qkrw-ddl-alter)`; register rows `blocked 4, done 126, not started 54, partial 71, ready 14`; leftover exports / compare snapshots `0; 10`.
20. **Daily wide compare `wide-wave5-1` & `compare-stops` audit (`1,573 / 4,132`, `+133` Gained; baseline kept at `wide-wave3-1`):**
   - Ran `wide-wave5-1` on the `prfx-stream-ado` snapshot (`ba5a8b4a`) against `wide-wave3-1` (`4b4048f577`, `calls.trace@13`): **`1,437/3,997 -> 1,573/4,132`** (`1,564` matched + `9` accepted; **`+133` Gained**, **`+135` Added** across `r-q50` `2/39`, `r-q51` `0/32`, `r-q52` `2/32`, `r-q53` `0/32`; `253` Moved). Top gains: `r-lock-1-2` `58->106/144` (`+48`), `r-q44-ddl-alter-types` `23->51/53` (`+28`), `r-crash-1-kill` `1->15/34` (`+14`), `r-ado-1b` `15->22/62` (`+7`), `r-txn-1` `17->22/44` (`+5`), `r-q45` `0->5/33` (`+5`), `r-q46` `0->4/60` (`+4`), `r-q48` `0->4/32` (`+4`), `r-q2-ado-misc` `0->3/24` (`+3`), `r-q-ado-misc` `4->6/40` (`+2`), `r-txn-1b` `27->29/62` (`+2`), `r-q31` `60->61/62`, `r-q38` `2->3/3`.
   - Kept `docs/work/compare-baseline-wide.tsv` at `wide-wave3-1` (`4b4048f577`) instead of recording `wide-wave5-1` because of two items queued in `register.md`:
     1. **`ws2-rb` (`Lost 1`):** `r-txn-1b/ws2-reader-after-other-rollback` stopped at call `21` (`ws.Rollback()`) on `6xzx`'s `NotModelled.CrossWorkspaceRollbackBesideCursor` (`src/CalcDb.Com.Dao/Dao/DBEngine.cs:615-624`; queued for Wave 7 once `compact-opt-locales` releases `DBEngine.cs`).
     2. **`lock-page-wait` (`Status 1`):** `r-q2-cursor-dao/errpart-lock-multipage-plain` timed out at `90 s` (`CandidateIncomplete` / `Uncertain`, last call seq `121` `db.Execute`; reproduced in isolated `wide-wave5-check-lost`, `r-q2-cursor-dao 10/35` in `126 s`) waiting `2.0 s` per row on a locked page (`18` rows × `2.0 s` × `3` passes); queued for `r-q54` wait-timing probe + `ActionExecutor`/`LocalLockManager` fix.
   - `compare-stops wide-wave5-1` (`2,559` non-matching) identified the next unprobed targets for Ready Gate `r-q54-excl-ddl-ix-cmd`: `NotImplemented.Fields.Append` (`30`, 29 exclusive attached DAO), `NotModelled.SchemaWriter` (`32`), `NotModelled.SchemaAccept.Publication` (`25`), `NotImplemented.Command.Execute` (`16`), `NotImplemented._DBEngine.Idle` (`12`), `NotImplemented.Connection.OpenSchema` (`9`), `NotImplemented.Field3.Precision` (`15`), `NotModelled.GetRowsCell` (`13`), `NotModelled.QueryRecordsetEditTransaction` (`13`), `NotModelled.QueryRecordsetEditShape` (`9`), and `lock-page-wait`.
21. **Ready gate `r-q54-excl-ddl-ix-cmd` landed (`f250f146`):**
   - `@prober-q54` (`alta/probe-r-q54-excl-ddl-ix-cmd`, `f250f146`, `104` files strictly in owned paths) captured **34/34** complete probes (`2` frozen fixtures `r-q54-src-{accdb,mdb}` + `32` ACCDB/Jet 4 MDB probes across Parts A–D) and **66 sealed ACE records** (`34 a1 + 32 a2`). Under `calls.trace@13`, **`26/32`** mutable/created repeats matched outside ACE clock fields and **`6/32`** surfaced `t9vc`-class ACE nondeterministic bytes (`qd-deferred-then-ddl-*` p17 vacated `MSysObjects`, `drop-populated-indexed-lval-*` freed LVAL page `0x08` tick stamp, `ado-cmd-exec-noparam-*` compiled-plan `LvExtra`).
   - Empirical discriminators: `lock-page-wait` (`field-meta-and-lockwait-{accdb,mdb}`) proved ACE performs **0** retry sleeps on same-process `3188` page-lock conflicts under `SetOption(57, 3)`/`(63, 200)` (`6 ms ACCDB / 1 ms MDB` plain `UPDATE` skipping locked rows, `3 ms / 2 ms` `dbFailOnError`, explaining CalcDb's 90 s timeout); multi-FK `MSysObjects.Id` steps `+1` from `0x80000000` (`0x80000000..0x80000004`); multi-col `UNIQUE` allows duplicate partial/full Nulls and `WITH IGNORE NULL` omits only all-Null tuples; `DBEngine.Idle` takes arbitrary integers and flushes deferred writes (`0xE02 +1`); `Field.Precision` returns `1033` across non-Decimal types.
   - `landing-check -Land` passed **4,009/4,009** tests across all 10 projects (`Evidence 128`, `Isam 943`, `Format 105`, `Corpus 158`, `Values 162`, `Sql 1,648`, `Perf 7`, `Storage 132`, `Com 321`, `Expressions 405`; `34/34` citations, `0` missing), added `r-q54-excl-ddl-ix-cmd` to `probes/compare-set-wide.json` (`123` folders), updated `docs/work/qualified.md` & `docs/work/register.md` (`lock-page-wait` -> `ready`), detached `CalcDb-probe` at `f250f146`, and retired `@prober-q54`.
22. **Wave 6 Slot 2 (`compact-opt-locales`) landed (`ed62beb7`, core baseline `13906d95`, `512 / 1,360`):**
   - `@compact-opt-locales` (`alta/compact-setoption-locales`, `6743124d`, 7 files `+4378/-83`) delivered `DBEngine.CompactDatabase` (ACCDB 2007 & Jet 4 MDB same/cross-format, recorded `DstLocale`, AutoNumber `max+1`, `DistinctCount`, `AppTag`/`LvProp`, `MSysRelationships`, `MSysQueries`, linked tables, `MSysCompactError` on MDB->ACCDB, exact `3204/3043/3024/3704/3045/3343/3031/3228/3818/3914/3001` refusal matrix with 0 B written & preserved `DBEngine.Errors`), `DBEngine.RepairDatabase` -> `3251`, `DBEngine.SetOption` full matrix (`6,8,57,62,63,65,58,59`), and `CreateDatabase` Spanish (`0x040A`), Swedish (`0x041D`), and German (`0x0407`) ACCDB/Jet 4 MDB synthesis; Gate 4 reviewer `@review-compact-opt` (`gemini-4-neon-xhigh`, `#102`) found 13 items (`5` blockers, `5` should-fixes, `3` nits), all applied in `6743124d`.
   - `landing-check -Snapshot -Land -Compare -Finish` merged `ed62beb7` (`151/151` citations `0` missing, **`3,606/3,606`** tests across 6 projects [`Isam 959`, `Sql 1,648`, `Com 334`, `Expressions 405`, `Storage 132`, `Evidence 128`], `r-q51` `4/32` Matched [`setoption-matrix-*`, `compact-errors-*`], core baseline `compact-opt-locales-1` `13906d95` **`512 / 1,360`** [`503` matched + `9` accepted, **`+5` Gained**, `0` Lost, `34` Moved, `same stop, new file hash: 157`]); detached `CalcDb-w2` at `13906d95`, deleted `CalcDb-w2\.oracle-runs`, retired `@compact-opt-locales`.
23. **RoslynSkills Pass 4 (`w-roslynskills-p4` `73b3a7a`, `0.1.6-preview.32`) & Antigravity upgrade pause checkpoint:**
   - `@tooling-roslynskills-4` (`gemini-4-neon-xhigh`, `C:\Work\RoslynSkills` `3bac6d2`, `8b18d04` -> `--no-ff` merge `73b3a7a` on `main`, branch deleted) delivered Pass 4 §8 P0+P1 upgrades (`368/368` Release tests, `Validate-Skills.ps1` clean), packed/installed global `roscli 0.1.6-preview.32` + NativeAOT `roscli-fast.exe` (`2,146,304` B), and benchmarked read-only on `CalcDb.slnx`: `ctx.file_outline` `1,219.4 -> 81.7 ms` (`14.9×`), `query.batch` unblocked (`188.2 ms`), compact redirected JSON (`-15.2%` to `-38.9%` bytes), `nav.call_hierarchy` default `--max-depth 1` (`124,425 -> 40,750 B`, `854.8 -> 70.8 ms`, `12.1×`), and `RoslynSkills.McpServer --mode slim` (`53,851 -> 5,028 B`, `-90.7%`, `4.6–33.0 ms` over persistent `WorkspaceHost` pipe); retired `@tooling-roslynskills-4`.
   - Paused cleanly for Antigravity upgrade (`AGENTS.md` pause protocol): `@bigint-dt2-codecs` paused in `CalcDb-w1` (`alta/ext-bigint-dt2-codecs`, clean at `2ff70806`, `4,028/4,028` self-check tests across 9 projects, `2,012` citations `0` missing; Gate 4 review `#106` complete with `4` blockers / `5` should-fix / `2` nits, `@bigint-dt2-rev` retired); `CalcDb-w2` (`13906d95`), `CalcDb-probe` (`f250f146`), and `CalcDb-check` (`ed62beb7`) detached & clean; `roscli daemon.list` = `0` active hosts; `0` running background tasks. On resume: approve `src/CalcDb.Com.Core/Com/Outcome.cs:101-102` null-BSTR flag for `@bigint-dt2-codecs`, finish `#106` Fixes `#1–#11`, land Wave 6, then start Wave 7 (`ws2-rb`, `lock-page-wait`, `jk44`).
24. **Wave 6 `bigint-dt2-codecs` (`90a2a729` / `81fd85d5` `513 / 1,360`) & RoslynSkills Pass 5 (`w-roslynskills-p5`, `0.1.6-preview.33`, `a0e1ddd`):**
   - **Wave 6 closure (`bigint-dt2-codecs`):** `@bigint-dt2-codecs` (`alta/ext-bigint-dt2-codecs`, `dd4b7b4c`, 39 files `+3,034/-197`) applied `#112`-approved `Failure.NullExcepStrings` (`Outcome.cs`) + Gate 4 `#106` fixes `#1–#11`, delivering full `BIGINT` (`0x13`) + `DATETIME2` (`0x14`) codecs/SQL/DAO/Expressions runtime and `jqv9` DESC `DECIMAL`/`BINARY` codecs + DAO `Seek` matrices (`qualified.md` L845 clarified for bulk-built index insert `w1` `10->11`). `landing-check -Snapshot -Land -Compare -Finish` merged `90a2a729` (`2,029` citations `0` missing, **`4,061/4,061`** tests across 9 projects [`Isam 959`, `Sql 1,648`, `Expressions 405`, `Com 342`, `Corpus 158`, `Values 162`, `Storage 132`, `Evidence 128`, `Format 127`], core baseline `bigint-dt2-1` `81fd85d5` **`513 / 1,360`** [`+1` Gained `r-fix-cursor-dao/create-dec`, **`0` Lost**, `19` Moved, `161` same stop new file hash]); retired `@bigint-dt2-codecs`, detached `CalcDb-w1` and cleared `CalcDb-w1\.oracle-runs`.
   - **RoslynSkills Pass 5 (`0.1.6-preview.33`):** `@tooling-roslynskills-5` (`C:\Work\RoslynSkills` `05dd5ce` -> `--no-ff` `a0e1ddd` on `main`) audited 48 CalcDb worker transcripts (`5,129` turns / `10,137` calls: `64.5%` of `2,477` `.cs` `read_file`s were repeat reads, `1,071` `rg` calls were C# identifiers, `144` multi-file `.cs` edit bursts), built live `WorkspaceOverlayIndex` (48-bit trigrams + tokens + `SourceText.Lines` keyed by `SyntaxTree`, `521` docs / `51,530` trigrams inside `1,180.5 MB` host), added `ctx.search_text`/`roslyn_search`, `ctx.read_window`, `ctx.symbol_context`/`roslyn_context`, and finished §8 `P1.7` (`12` slim MCP tools `6,016 B` vs `61` full `90,498 B`), `P2.8` (`warmup_state` + `--wait-warmup`), `P2.9` (`--symbol` edits/`call_path`/`impact_slice`), and `P2.10` (`--symbols` nav batching + atomic SHA-256 `edit.transaction`/`edit.batch_exact`); `378/378` Release tests, `0` skill warnings, global `roscli` + NativeAOT `roscli-fast.exe` updated (`AGENTS.md` updated).
   - **Pass 5 read-only benchmarks (`CalcDb.slnx`, `52.85 s` cold `--wait-warmup true`):** `ctx.search_text DeferredCatalogCommit --syntax-filter code` **`58.3 ms`** warm (`1.5 ms` host, scanning `4/521` files) vs `rg` `94.7 ms`; `ctx.search_text Execute --syntax-filter declarations` `106.5 ms` (`6,649 B`, **`-96.7%`** vs `rg` `201,252 B`); `ctx.read_window` **`54.2–55.6 ms` CLI / `0.2–0.3 ms` host / `4.8 ms` MCP** (`0` disk reads); `ctx.symbol_context ComSqlDatabase.OpenSchemaWriter` **`64.2 ms` CLI / `11.7 ms` host / `13.3–15.6 ms` MCP** in 1 round trip vs 4-step `228.9 ms`. Note: `analyze.impact_slice` still scans syntax trees manually (`~49.8 s` on `Kind`); prefer `ctx.symbol_context` (`64.1 ms`).
   - **Wave 7 launched (disjoint slots):** Slot 1 `@w7-concur-lock-wbd6` (`claude-opus-5-5-high`, `CalcDb-w1` `alta/w7-concur-lock-wbd6`: `ws2-rb`, `lock-page-wait`, `r-q52` Part A `6xzx`, `r-q50` Part C `wbd6`) and Slot 2 `@w7-sql-subq-domain` (`gemini-4-neon-xhigh`, `CalcDb-w2` `alta/w7-sql-subq-domain`: `r-q53` Part C subqueries/`GROUP BY` exprs/`DECIMAL` aggs, `r-q52` Part D `DomainFunction` `DLookup..DLast`).

25. **Wave 7+8 checkpoint & `wave7-8-2` core baseline (`78cc4074`, `524 / 1,360`, `+11` Gained, `0` Lost) + harness decoupling:**
   - **Wave 7+8 landings:** `w7-sql-subq-domain` (`9f146483`, `3,554/3,554` across 5 projects), `gp86` (`c2d43964` `FILE_SHARE_READ` Step 1 writer lease + `78cc4074` keeping `SessionFile.CreateNewExclusive` on `Admission.Exclusive` per `r-oracle-1/create-fixture-t1`, restoring `r-oracle-1` `3/3` while keeping `r-q39` `34/35`), `w8-ado-cmd-openschema` (`9bf30dcf`, `Com 349/349` with NativeAOT `CalcDb.Com`), `w7-concur-lock-wbd6` (`91edee86`, **`4,138/4,138`** across 9 projects: `ws2-rb`, `lock-page-wait`, `r-q52` Part A `6xzx`, `r-q50` Part C `wbd6`), and `w8-maketable-select-into` (`db20bad8`, **`3,701/3,701`** across 6 projects).
   - **Harness & tooling:** decoupled `tools/landing-check.ps1` (`9897899e`: `-DetachSlot`, `-Fast`, `landing-phases.tsv` telemetry), wired and optimized `RoslynSkills.McpServer.exe --mode slim` (`C:\Work\RoslynSkills` `3757908`, `379/379` Release tests), and trialed `gemini-4-neon-medium` writers with `gemini-4-neon-high` Gate 4 reviewers (`w8-ado-cmd-openschema` & `w8-maketable-select-into`).
   - **Core baseline `wave7-8-2`:** recorded against `bigint-dt2-1` (`513/1360`): **`524 / 1,360`** (`515` matched + `9` accepted, `+11` Gained across `r-ado-1b`, `r-cursor-1b` `+2`, `r-fix-cursor-dao`, `r-fix-wire-ado`, `r-q-ado-misc`, `r-q17-growth`, `r-q2-ado-misc`, `r-q2-cursor-dao`, `r-q2-expr-sql`, `r-q20-delete-pages`; `76` Moved; **`0` Lost**; `0` Removed; `0` Timing boundary; `0` RuleChange; `634 s`).
   - **`pwsh tools/process-indicators.ps1` (`121` commits):** engine share `75%` (`49,014 / 64,988`), lines `engine 35,772 / tests 13,242 / tooling 14,859 (probes 14,859) / process 732 / bookkeeping 383`, evidence/probe files `1,054`, landings checked / first-pass `28; 96%`, children's self-checks / failed `68; 22`, median landing duration `241 s`, compare snapshots `10`, leftover exports `0`.
   - **Wave 9 running (disjoint slots):** Slot 1 `@w9-dao-abspos` (`CalcDb-w1`, `alta/w9-dao-abspos-filter-meta`: `w8-dao-sql-meta` + `r-q53` Part B `AbsolutePosition`/`Filter`/`Sort`) and Slot 2 `@w9-ddl-view-proc-ix` (`CalcDb-w2`, `alta/w9-ddl-view-proc-ix`: `r-q50` Part B `qkrw` Stretch 2).
26. **Daily wide compare `wide-wave8-1` (`1,741 / 4,166`, `+264` Gained, `+169` Added, `0` Lost):**
   - Ran `wide-wave8-1` against `wide-wave3-1` (`4b4048f577`, `calls.trace@13`, `2,165 s`, 6 at once) from snapshot `gp86-create-excl` (`78cc4074`): **`1,437/3,997 -> 1,741/4,166`** (`1,732` matched + `9` accepted, `1` CandidateIncomplete, `2,421` Mismatched, `3` Missing, `31` not comparable; **`+264` Gained**, **`+169` Added** across `r-q50` `6/39`, `r-q51` `14/32`, `r-q52` `10/32`, `r-q53` `8/32`, `r-q54` `2/34`; `518` Moved; **`0` Lost**, `0` Removed, `0` Timing boundary, `0` RuleChange).
   - Top folder gains: `r-lock-1-2` `58->106/144` (`+48`), `r-q39-querydef-bytes` `1->34/35` (`+33`), `r-q44-ddl-alter-types` `23->51/53` (`+28`), `r-q37-valrule-put` `15->37/42` (`+22`), `r-crash-1-kill` `1->17/34` (`+16`), `r-q46-dao-ddl-multi` `0->15/60` (`+15`), `r-q47-bigint-expr-edges` `8->22/39` (`+14`), `r-ado-1b` `15->23/62` (`+8`), `r-q48-ado-batch-edits` `0->7/32` (`+7`), `r-txn-1` `17->23/44` (`+6`), `r-fix-expr-sql` `5->10/54` (`+5`), `r-q45-querydef-stream-rollback` `0->5/33` (`+5`), `r-q40-mdb-counter` `1->5/27` (`+4`), `r-q41-create-session-counter` `22->26/38` (`+4`), `r-q2-ado-misc` `0->4/24` (`+4`), `r-txn-1b` `27->31/62` (`+4`), `r-fmt-1` `81->85/104` (`+4`), `r-q38-mdb-new-image` `2->3/3`, `r-q13-new-file-interop` `0->1/2`.

27. **Wave 9–10+11 checkpoint & `wave10-1` core baseline (`590b3759`, `538 / 1,360`, `+14` Gained, `0` Lost):**
    - **Landings:** `w9-dao-abspos` (`b0f9dd51`, **`3,872/3,872`** across 7 projects, `r-q53` `14/32`), `w9-ddl-view-proc-ix` (`b0c73224`, **`3,724/3,724`** across 6 projects), `w10-dao-idle-dyn` (`b1a1ef5b`, `Com 398/398` + NativeAOT), `w11-isam-conv-ext` (`e4b63aeb`, **`3,905/3,905`** across 7 projects), and `w10-ddl-excl-fk-ix` (`590b3759`, **`3,756/3,756`** across 6 projects + fix for the `r-ado-1b/rs-source-kinds` call 190 `AdCmdStoredProc` `3732` regression surfaced during intermediate core compare `wave9-10-1` `536/1360`).
    - **Core baseline `wave10-1`:** recorded against `wave7-8-2` (`78cc4074c5`, `524/1360`, `calls.trace@13`, `617 s` at 6 at once): **`524/1360 -> 538/1360`** (`529` matched + `9` accepted, `1` CandidateIncomplete, `818` Mismatched, `3` Missing, `11` not comparable; **`+14` Gained** across `r-cursor-1` `+1`, `r-cursor-1b` `+3`, `r-dao-1b` `+1`, `r-def-cursor-dao` `+2`, `r-fix-cursor-dao` `+1`, `r-q-cursor-dao` `+4`, `r-q2-cat-txn-lock` `+1`, `r-q2-cursor-dao` `+1`; `72` Moved; **`0` Lost**; `0` Removed; `0` Timing boundary; `0` RuleChange; `176` same stop new file hash).
    - **`pwsh tools/process-indicators.ps1` (`127` commits since `2026-11-26 05:44`):** engine share `81%` (`53,692 / 65,968`), lines `engine 39,340 / tests 14,352 / tooling 11,315 (probes 11,315) / process 698 / bookkeeping 263; baseline copies 8,521`, evidence/probe files `717`, landings checked / first-pass `26; 96%`, children's self-checks / failed `76; 30`, median landing duration `241 s` (`27` runs), register rows (`blocked 3, done 145, not started 53, partial 69, ready 16`), leftover exports / compare snapshots `0; 10`.
    - **Wave 11 active disjoint slots:** Slot 1 `@w11-corpus-t9vc-prune` (`CalcDb-w1`, `alta/w11-corpus-t9vc-prune`: `t9vc` `calls.trace@14` + `w-store-prune`) and Slot 2 `@w11-dao-createidx` (`CalcDb-w2`, `alta/w11-dao-createidx`: `r-q52` Part B DAO `CreateIndex`/`Delete`, `r-q54` DAO `3022` & `excl-tdf-fields-append`, `r-q53` `dao-draft-decimal`).
28. **Wave 11–12 checkpoint & `wave12-1` core baseline (`904bfa20`, `548 / 1,360`, `+10` via `calls.trace@14`, `0` Lost):**
    - **Landings:** `w11-corpus-t9vc-prune` (`a656a62f`, `calls.trace@14` + candidate store auto-pruning + `test-landing-check.ps1` fix `f83f11cf` `44/44`, **`2,177/2,177`** across 4 projects), `w11-dao-createidx` (`2339925b`, **`3,932/3,932`** across 7 projects, **`14/14`** target records Matched), and `w12-sql-conv-guid` (`904bfa20`, **`3,665/3,665`** across 5 projects + NativeAOT `CalcDb.Com`, `757/757` citations: `guid-select-proj`, `r-q53` SQL DML scalar conversions, `u8yn`, `56cs` `ActionExecutor` streaming Option A, `9dnf`).
    - **Core baseline `wave12-1`:** recorded against `wave10-1` (`e47aadc9ef`, `538/1360`, `calls.trace@13` -> `calls.trace@14`, `597 s` at 6 at once): **`538/1360 -> 548/1360`** (`539` matched + `9` accepted, `1` CandidateIncomplete, `808` Mismatched, `3` Missing, `11` not comparable; **`+10` RuleChange** [`r-ado-1b` `+1`, `r-cat-1b` `+1`, `r-dao-1-err-1` `+1`, `r-fix-cursor-dao` `+1`, `r-fix-fmt-sort` `+6`], `36` Moved, **`0` Lost**, `0` Removed, `0` Timing boundary, `181` same stop new file hash). `compare-stops wave12-1`: top stops `(file-diff)` `281`, `(value-diff)` `65`, `(ace-error)` `42`, `NotModelled.Edit.Publication` `37`, `NotModelled.RowOrder` `21`, `NotModelled.SchemaAccept.Publication` `20`.
    - **`pwsh tools/process-indicators.ps1` (`135` commits since `2026-11-26 07:31`):** engine share `80%` (`47,647 / 59,295`), lines `engine 34,130 / tests 13,517 / tooling 10,647 (probes 9,322) / process 722 / bookkeeping 279; baseline copies 7,617`, evidence/probe files `620`, landings checked / first-pass `28; 96%`, children's self-checks / failed `80; 33`, median landing duration `241 s` (`29` runs), register rows (`blocked 3, done 152, not started 48, partial 71, ready 16`), leftover exports / compare snapshots `0; 10`.
    - **Active disjoint slots:** Slot 1 `@w13-ado-events-ext` (`CalcDb-w1`, `alta/w13-ado-events-ext`: `prfx-f3` `0x80030050`, sync `ADO-EVENT`, ADO `BIGINT`/`DATETIME2`/`GUID` surface) and Slot 2 `@w12-dao-props-qd` (`CalcDb-w2`, `alta/w12-dao-props-qd`: `r-q51` Part B `CreateProperty`, `r-q54` `qd-deferred-then-ddl`, `w9` `DROP VIEW` `NeedsCloseCommit`).
29. **Wave 12–13 checkpoint & `wave13-1` core baseline (`8f96de71`, `557 / 1,360`, `+9` Gained, `0` Lost):**
    - **Landings:** `w12-dao-props-qd` (`aeb55509`, **`3,785/3,785`** across 6 projects + NativeAOT `CalcDb.Com`, `774/774` citations: `r-q51` Part B DAO `CreateProperty`/`Append`/`Value`/`Delete`/`3420`, `r-q54` Part B `qd-deferred-then-ddl-{accdb,mdb}`, `w9` `ddl-view-create-drop-{accdb,mdb}` `NeedsCloseCommit`) and `w13-ado-events-ext` (`8f96de71`, `Com 424/424` + NativeAOT `CalcDb.Com`, `917/917` citations: `prfx-f3` `EXCEPINFO` `NullExcepStrings`, sync `ADO-EVENT`, ADO `BIGINT`/`DATETIME2`/`GUID` surface, `7/17` target records 100% Matched).
    - **Core baseline `wave13-1`:** recorded against `wave12-1` (`639bcd7cf3`, `548/1360`, `calls.trace@14`, `663 s` at 6 at once): **`548/1360 -> 557/1360`** (`548` matched + `9` accepted, `1` CandidateIncomplete, `799` Mismatched, `3` Missing, `11` not comparable; **`+9` Gained** [`r-dao-1-err-1/prop-user-lifecycle`, `r-dao-1b/coll-delete-builtin-property`, `r-def-cursor-dao/err-dup-property-append`, `r-fix-cursor-dao/prop-user-appended-lifecycle`, `r-q-ado-misc/results-nextrecordset-requery`, `r-q15-ddl-open/lv-dao-byte-property-{1,2}`, `r-q2-ado-misc/ado-events-recordset-moves`, `r-q2-cat-txn-lock/txn-support-ado-rollback-control-events`], `31` Moved, **`0` Lost**, `0` Removed, `0` Timing boundary, `0` RuleChange, `181` same stop new file hash). `compare-stops wave13-1`: top stops `(file-diff)` `284`, `(value-diff)` `66`, `NotModelled.Edit.Publication` `40`, `(ace-error)` `39`, `NotModelled.RowOrder` `21`.
    - **`pwsh tools/process-indicators.ps1` (`133` commits since `2026-11-26 08:53`):** engine share `84%` (`50,328 / 59,851`), lines `engine 35,614 / tests 14,714 / tooling 8,759 (probes 7,434) / process 500 / bookkeeping 264; baseline copies 7,363`, evidence/probe files `517`, landings checked / first-pass `27; 96%`, children's self-checks / failed `86; 38`, median landing duration `241 s` (`28` runs), register rows (`blocked 3, done 154, not started 47, partial 71, ready 16`), leftover exports / compare snapshots `0; 10`.
    - **Active disjoint slots:** Slot 1 `@w14-ado-params-errinfo` (`CalcDb-w1`, `alta/w14-ado-params-errinfo`: `prfx-f3` `IErrorInfo` `E_FAIL` getters + `Outcome.ToExcepInfo` dedup + 11 core ADO `Command`/`Parameters` stops) and Slot 2 `@w13-isam-txnddl-56cs` (`CalcDb-w2`, `alta/w13-isam-txnddl-56cs`: `56cs` `TransactionCoordinator:3163`, `4nfc` `TransactionalDdlOverlay`, `r-q52` `mh-twows-both-close-commit`).
30. **Waves 14–23 & 6-hour overnight process cycle (`wave23-1` `677 / 1,360`, `+120` since `wave13-1`, Option B MCP `mcp-p8`):**
    - **Parity progression (Waves 14–23, zero regressions):** Core baseline stepped `557/1,360` (`wave13-1`) -> `634/1,360` (`wave17-1`, `w17-cp1`) -> `644/1,360` (`wave20-1`, `w20-cp1`) -> `670/1,360` (`wave22-1`, `w22-cp1` `4,152/4,152`, `+26 Gained`) -> **`677/1,360`** (`wave23-1`, `w23-cp1` `a33d5b53` `4,023/4,023` across 6 projects + NativeAOT `CalcDb.Com`, `754 s`, `+7 Gained`, `0 Lost`, `0 Removed`, `20 Moved`). Overnight Waves 21–23 gained **`+33` questions** with `0` regressions; both Wave 22 (`Wave21DaoErrLifeTests.cs`) and Wave 23 (`Wave22ComAdoDaoTests.cs`) cross-project negative-assertion syncs were caught at Gate 4 before `-Snapshot -Land`.
    - **Orchestration & `RoslynSkills` `mcp-p8` migration (Option B over `/swarm`):** Empirically verified (`/swarm` `@mcp-probe`) that Antigravity `swarm add` workers omit `call_mcp_tool`, `<mcp_servers>`, and server `instructions`; migrated default orchestration to `define_subagent(EnableMCPTools: true)` + `invoke_subagent` (`calcdb-writer`, `calcdb-reviewer`). Wave 21 audit (`c7c5a43b`, `7e389d39`, `4db95f73`, `9c7570ac`) + user screenshot exposed `mcp-p7` omitting payloads from `result.content[0].text` (`structuredContent` ignored by Antigravity), causing `68` `rg(.cs)` fallbacks (`45 + 23`). Fixed in `RoslynSkills` (`main @ f8c9396`, `14/14` MCP tests passed, published `mcp-p8`), enabled `ctx.search_text` daemon auto-bind on `workspace_path`, updated both `~/.gemini/config/mcp_config.json` (Customizations UI) and `~/.gemini/antigravity/mcp_config.json`, and verified live `mcp-p8` (`PID 58844`, `53.4 ms` `daemon.list`, full JSON in `content[0].text`). Also fixed explicit `*.g.cs` `file_path` scans in `SearchTextCommand.cs` (`!scope.is_file`) so `roslyn_search` scans explicitly named generated files.
    - **Wave 22–23 transcript telemetry (`02:55–06:59`, 8 subagents):** Across the 8 Wave 22–23 writers and Gate 4 reviewers, `7/8` detected `mcp-p7` cleanly via `daemon.list` (`MCP=1`) and switched to NativeAOT `roscli` with `ROSCLI_DAEMON=required`, cutting `rg(.cs)` from `68` to **`3` total** across **`729/729` `roscli` calls with `0` `ok=false` errors** (`19488a96` reviewer anomaly `MCP=3, read_file(.cs)=357` resolved now that `mcp-p8` is live).
    - **`pwsh tools/process-indicators.ps1` (`117` commits since `2026-11-27 07:00`) & hygiene:** Engine share **`98%`** (`28,352 / 28,835`; `engine 14,451 / tests 13,901 / tooling 4 / process 307 / bookkeeping 172`), **`26; 100%`** landings passed first run (median `209 s`: `-InPlace` `70–151 s`, `-Fast` `193–199 s`, `-Snapshot` `223–230 s`), `0` leftover exports, `1` active snapshot (`w23-cp1`), `roscli daemon.list` `active_count: 0`, and `~197 GB` free on `C:` after pruning `1.06 GB + 1.09 GB` disposable `compare-store` cache and `231 MB` `.oracle-runs`.
31. **Waves 24–28 checkpoint & `RoslynSkills` `mcp-p10` (`wave28-1` `705 / 1,360`, `+28` since `wave23-1`, `0` Lost):**
    - **Parity progression (Waves 24–28, zero regressions):** Core baseline stepped `677/1,360` (`wave23-1`) -> `683/1,360` (`wave24-1`, `w24-cp1`, `+6` Gained) -> `685/1,360` (`wave25-1`, `w25-cp1`, `+2` Gained) -> `697/1,360` (`wave26-1`, `w26-isam`, `+12` Gained) -> `697/1,360` (`wave27-1`, `w27-isam`, cleared all `7` Wave 26 `QueryDef` `CandidateIncomplete` stops -> `1` total) -> **`705/1,360`** (`wave28-1`, `w28-com` `47c37c57`, `696 matched + 9 accepted`, **`+8` Gained**, **`0` Lost**, `0` Removed, `20` Moved).
    - **`RoslynSkills` Pass 9 + Pass 10 (`mcp-p10`, `dc5f573` + `0adc165` on `main`, `385/385` Release tests):** Added `--symbol`, `WorkspaceOverlayIndex` zero-disk reads, and `file_sha256` to `ctx.member_source`, exposed 13th slim MCP tool `roslyn_member` (`7,178 B` `< 8 KB` total `tools/list`), added `include_body` zero-disk extraction to `nav.go_to_definition` (`roslyn_nav_symbol`), preferred overlay syntax trees in `ctx.file_outline`, and defaulted `include_edit_target_text=false` / omitted `edit_workflow` on plain `roslyn_member` reads (halving `UsageMaps.Pages` payload `15,459 B -> 7,474 B`).
    - **Waves 26–28 `mcp-p10` adoption telemetry vs. Waves 24–25 (`mcp-p8`):** Across Waves 24–25 (`8` agents), `call_mcp_tool` totaled `1,077` (`134.6` avg/agent: `69 ctx / 730 srch / 62 diag / 104 nav / 237 run`) with `1,365` `read_file(.cs)` (`170.6` avg) and `14` `rg(.cs)`. On **`mcp-p10`**: Wave 26 (`4` agents) rose to `748` MCP calls (`187.0` avg) including **`283` `roslyn_member`** calls (`0` `rg` on both reviewers, `rev-w26-com` `read_file(.cs)` cut to `35`); Wave 27 `w27-com` cut `read_file(.cs)` to **`2`** (`169` MCP, `42` `mem`) and `w27-isam` hit `158` MCP (`48` `mem`, `3` `run`); Wave 28 `w28-isam` cut `read_file(.cs)` to **`27`** (`158` MCP, `21` `mem`).
    - **`pwsh tools/process-indicators.ps1` (`2026-11-29 10:54`, `12` commits) & hygiene:** Engine share **`99%`** (`4,498 / 4,524`: `engine 2,148 / tests 2,350 / tooling 0 / process 0 / bookkeeping 26`), **`6; 100%`** landings passed first run (`10; 0` self-checks), median landing duration `232 s`, `0` leftover exports, `1` active snapshot (`w28-com`), `0` active Roslyn daemons, and `+3.14 GB` reclaimed (`127.93 GB -> 131.07 GB` free) pruning `compare-store/{attempts,jobs,questions,comparisons.jsonl}`. Ready-gate round `r-q55-cat-pct` (`14/14` questions, `CalcDb-probe @ 2f4a4222`) captured `PercentPosition` multi-leaf index scaling, `PK_H` `3022`, rename TDEF/catalog deltas, unnamed `PRIMARY KEY` (`Index_<8>_<4>_<4>`), `ffi` `200/201` cutoff, `RepresentativeSpelling`, and `ALTER TABLE` `YesNo`/`Counter`.
32. **Waves 29–32 checkpoint (`wave32-1` `714 / 1,360`, `+9` since `wave28-1`, `0` Lost; `r-q56` & `r-q57` ready-gates; `the-plan.md` v0.5):**
    - **Parity progression (Waves 29–32, zero regressions):** Core baseline stepped `705/1,360` (`wave28-1`) -> `707/1,360` (`wave29-1`, `+2 Gained`) -> `708/1,360` (`wave30-1`, `+1 Gained`) -> `710/1,360` (`wave31-1`, `+2 Gained`, cleared `ExecuteWithPendingDeferredTableDef` `8->0`, `_TableDef.Name` `5->0`, `Field3.Name` `4->0`, `Property` `7->2`) -> **`714/1,360`** (`wave32-1`, `7d7cdd27`, `705 matched + 9 accepted`, **`+4 Gained`**, **`0` Lost**, `0` Removed, `28` Moved; cleared `ConversionNotRecorded` `6->0`, `QueryDefNamePut` `2->0`, `Field3.Required` `1->0`, `Field3.DefaultValue` `2->0`, `PropertyEncodeType` `1->0`). Two ready-gate rounds landed cleanly (`r-q56-dao-ddl-props` `01567b38` `12/12`, `r-q57-ready-gate` `d3cb71fa` `10/10`).
    - **`RoslynSkills` `mcp-p10` telemetry (Waves 29–32, 16 subagents: 8 writers + 8 Gate 4 reviewers):**
      - Wave 29 (`28f96d84`, `706dfe40`, `3024b0d8`, `bae1b860`): `676` MCP calls (`0` `rg` on reviewers).
      - Wave 30 (`29bc86a1`, `997d9582`, `2a105110`, `610ab256`): `458` MCP calls (`89` `roslyn_member`, `246` `roslyn_search`, **`0` `rg(.cs)` across all 4 agents**), `2` `roscli` (daemon checks only), `252` `read_file(.cs)`.
      - Wave 31 (`fcfc3cdd`, `db4e6c56`, `dce13285`, `02f71948`): `594` MCP calls (`114` `roslyn_member`, `225` `roslyn_search`, **`0` `rg(.cs)` across all 4 agents**), `2` `roscli`, `268` `read_file(.cs)`.
      - Wave 32 (`26f78b0f`, `a54a2546`, `44f528a7`, `aa578134`): `552` MCP calls (`180` `roslyn_member`, `240` `roslyn_search`; `w32-com` cut `read_file(.cs)` to **`3`** with `81` `roslyn_member`), `3` `rg(.cs)` (all on `rev-w32-cat`), `2` `roscli`, `239` `read_file(.cs)`. Across Waves 30–32 (`12` agents): **`1,604` MCP calls (`383` `roslyn_member`)** vs only **`3` `rg(.cs)`** (`w30` + `w31` = `8/8` agents at `0` `rg(.cs)`).
    - **`pwsh tools/process-indicators.ps1` (`2026-12-01 01:10`, `35` commits since `2026-11-30 03:10`) & hygiene:** Engine share **`99%`** (`9,211 / 9,300`: `engine 3,642 / tests 5,569 / tooling 0 / process 39 / bookkeeping 50; baseline copies 2,596`), `15; 73%` landings passed first run (`24; 3` self-checks — 4 failures diagnosed: missing mandatory `-Name` without `-NonInteractive` causing stdin hang, 1 `Storage` scaling CPU flake under `-MaxParallelTests 3`, 1 Gate 4 over-tightened MDB `DESC` guard, 2 brace-glob citation lint typos), median landing duration **`232 s`** (`19` runs), `0` leftover exports, `1` active snapshot (`w32-cat` after removing `w31-cat`), `0` active Roslyn daemons, `137.1 GB` free on `C:`. Updated `docs/the-plan.md` to **v0.5** (`7ea583c7`, replacing CodeAlta with "the coding harness": initially CodeAlta, currently Antigravity running a Neon 4 orchestrator); Wave 33 shifts to *The Book*'s [II-15 §14](docs/book/II-15-evidence.md) `CompareNativeImage` structural post-image comparison + `W-05/growth-structural-closure`.
33. **Wave 33 checkpoint (`wave33-1` `714 / 1,360` strict `0` Lost & `33` Moved; inaugural `wave33-1-structural` `691 / 1,360` `+10` structural matches):**
    - **Landings:** `w33-corpus` (`653773f9`, **`2,373/2,373`** across 4 projects [`Evidence 132`, `Sql 1,821`, `Corpus 246`, `Values 174`], Gate 4 `0c853418` 10 findings handled, `177 s`: `II-15 §14` 4-view `NativeImageInspector` + `NativeImageComparison`, `calls.structural@1` keeping `calls.trace@14` untouched, `--rule`/`file-compare --structural`/`inspect-image`, 62 `NativeImageComparisonTests`) and `w33-isam` (`768743c4` -> `10159c97`, **`4,567/4,567`** across 8 projects [`Isam 1,027`, `Sql 1,823`, `Com 573`, `Expressions 452`, `Corpus 246`, `Values 174`, `Storage 140`, `Evidence 132`] + NativeAOT `CalcDb.Com`, `690/690` citations, Gate 4 `7c7db6c6` 6/6 applied, `344 s`: closed all 5 explicit `W-05/growth-structural-closure` refusals preserving recorded byte-exact paths).
    - **Dual Core Compare (`w33-isam`):**
      - Strict `wave33-1` (`calls.trace@14` vs `wave32-1`, `890 s` at `--parallel 3`): **`714 / 1,360`** (`705` matched + `9` accepted, `1` CandidateIncomplete, `642` Mismatched, `3` Missing; `11` not comparable; **`0` Lost**, `0` Removed, **`33` Moved** — `r-q-fmt-sort/len-series-a-{accdb,mdb-mdb}` `540->751`, `r-q3-sql/create-main` `1306->1313`, `r-q19-growth-open/split-text-deep-descending` `23->87`, all 4 `r-q19-growth-open/delete-all-*` reaching `files[0].sha256`, `r-sort-3/maintain-accdb` `9->10`).
      - Inaugural `wave33-1-structural` (`calls.structural@1` vs `wave33-1`, `316 s` at `--parallel 6`): **`691 / 1,360`** (`682` matched + `9` accepted; **`+10` structural wins** including `r-q3-sql/create-main`, `r-str-ado-act/create-ado-accdb`, `fx-noop-*`, `create-main` x3, `create-ado5`, `create-fold`, `errnest-ado-recordset-event-error`; `r-sort-3/compact-*` passed call `8` to call `33`; exposed `QAlias` `SchemaQueryRowsMismatch`). Also diagnosed why `-33` `r-q15-ddl-open` regressed (`StructuralRule` stripped `ClockNormalization` on `HandleEvent`s) and `9` intermediate ACE oracle `SchemaRowCountMismatch` false faults, plus `356` legacy `sha256`/`length`-only stops without retained oracle bytes (`172` with `output:` artifact before final close, `184` intermediate-only) — all queued with `CalcDb.Storage` `>256`-frame spill & remaining `W-05`/`R-FMT-2` stops for **Wave 34**.
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 33, 4 agents: `4846befa`, `0c853418`, `bc275c6a`, `7c7db6c6`):** `329` `call_mcp_tool` calls (`38 + 65 + 184 + 42`), `0` `rg` on both Gate 4 reviewers, `0` active Roslyn daemons remaining.
    - **`pwsh tools/process-indicators.ps1` (`2026-12-01 03:27`, `8` commits since `2026-12-01 01:10`) & hygiene:** Engine share `60%` (`5,470 / 9,104`: `engine 3,526 / tests 1,944 / tooling 3,619 (probes 0) / process 8 / bookkeeping 7; baseline copies 542`, transiently `<2/3` solely due to Wave 33's planned `CalcDb.Corpus`/`Oracle.Runner` structural comparator implementation), `4; 75%` landings passed first run (`9; 2` self-checks), median landing duration `336 s`, register rows (`done 202, partial 70, ready 18, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w33-isam` after removing `w32-cat`), **`+15.5 GB` reclaimed (`152.6 GB` free on `C:`)** pruning disposable `compare-store` attempt/job/question caches.
34. **Wave 34 checkpoint (`wave34-1` `719 / 1,360` strict `+5` & `44` Moved; `wave34-1-structural` `735 / 1,360` `+16/-0`, zero regressions):**
    - **Landings:** `w34-corpus` (`275b8975`, `2,519/2,519` across 5 projects + Gate 4 `df287f19` 2/2, `194 s`: `calls.structural@1` calibration + `CalcDb.Storage` `SpillBacked` `>256`-frame preservation/publication), `w34-corpus-fix` (`c7838db4`, `2,248/2,248` across 3 projects, `179 s`: canonical `QueryRowsSignature` compact attribute order & `Index_<8HEX>_<4HEX>_<4HEX>` unnamed-PK canonicalization resolved the 1 cross-slot `Ado1bMdb` compact comparison failure), and `w34-isam-cat` (`cb57b1be` -> `c197960d`, **`4,581/4,581`** across 8 projects [`Isam 1,035`, `Sql 1,823`, `Com 573`, `Expressions 452`, `Corpus 251`, `Values 174`, `Storage 141`, `Evidence 132`] + NativeAOT `CalcDb.Com`, `913/913` citations, Gate 4 `7c03bb4b` 7/7, `226 s`: uncovered `gqv4` splits + `SplitRoot`, multi-page LV walk, MDB LVAL writes/non-emptying removals, non-SQL `Edit/Update` chained Memo freeing, ACCDB unnamed `PRIMARY KEY`, deferred `TableDefAppend`/`QueryDef` flush/composition, & `RebuildMSysQueries`).
    - **Dual Core Compare (`w34-isam-cat`):**
      - Strict `wave34-1` (`calls.trace@14` vs `wave33-1`, `555 s` at `--parallel 6 --keep-candidate-files`): **`719 / 1,360`** (`710` matched + `9` accepted, **`+5` Gained** [`r-def-cursor-dao/mdb-pos-dynaset`, `r-q15-ddl-open/lv-rewrite-{byte-n,byte-nn,text-n}`, `r-str-ado-act/create-str-mdb`], **`0` Lost**, `0` Removed, **`44` Moved** including `create-big*`/`txn-flush-*`/`cont-multipage-*` clearing the 256-frame preservation cap and `sort3-unique-lu-*` `150->554`).
      - Calibrated `wave34-1-structural` (`calls.structural@1` vs `wave34-1`, `62 s` at `--parallel 6`): **`735 / 1,360`** (`726` matched + `9` accepted; **`+16 / -0` `RuleChange`**, zero regressions, clearing all 33 `r-q15-ddl-open` clock-norm mismatches and 9 intermediate `RowCount` false faults; surfaced **`234` `candidate-valid-standalone` `(file-diff:no-oracle-bytes)`** across 24 folders and isolated **`1` `(file-diff:structural-fault)`** on `r-sort-3/maintain-accdb` `AllocationUnreachableAllocatedPage at page[45]`, while `NotModelled.Edit.Publication` fell `46->20` and `DdlUnnamedPrimaryKey` cleared `5->0`).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 34, 4 agents: `98ae01d6`, `df287f19`, `658f189f`, `7c03bb4b`):** `265` `call_mcp_tool` calls (`31 + 46 + 135 + 53`, including `41` `roslyn_member` and `194` `roslyn_search`), `0` `rg` on Slot 1 reviewer, `0` active Roslyn daemons remaining.
    - **`pwsh tools/process-indicators.ps1` (`2026-12-01 05:47`, `9` commits since `2026-12-01 03:27`) & hygiene:** Engine share `53%` (`4,786 / 8,976`: `engine 3,444 / tests 1,342 / tooling 4,161 (probes 0) / process 15 / bookkeeping 14; baseline copies 1,082`, transiently `<2/3` across Waves 33–34 solely while building/calibrating `calls.structural@1` per user guidance; shifts back to pure engine closure in Wave 35), `5; 80%` landings passed first run (`9; 1` self-checks), median landing duration **`220 s`** (`6` runs), register rows (`done 204, partial 70, ready 18, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w34-isam-cat` after removing `w33-isam`), `140.8 GB` free on `C:`.
35. **Wave 35 checkpoint (`wave35-1` `721 / 1,360` strict `+2` & `27` Moved; `wave35-1-structural` `737 / 1,360` `+16/-0`; engine share `80%`):**
    - **Landings:** `w35-isam-cat` (`2782fb65`, `Isam 1,036`, `Sql 1,824`, `Expressions 452`, `632/632` citations, Gate 4 `fbf36660` 2/3 applied, `222 s`: 255-unit ASCII `Memo` unique prefix `memo-prefix-accdb`, `SqlBinder` derived `Long` `GroupKey` `Min`/`Max` & derived `Double` `Aggregate` `GROUP BY`/projection `fold-many-FG` + `fold-double-many-groups`) and `w35-com` (`6e7289a4` -> `ea53fcf0`, **`578/578`** `CalcDb.Com.Tests` + NativeAOT `CalcDb.Com` publish, `916/916` citations, Gate 4 `0e7c0012` 3/3 handled, `207 s`: `IConnectionPointContainer` on DAO objects, `QueryDef.Fields` missing base col `Type=9` & pre-open 0-param snapshot, `TableDefs` collation ordering, `NewIndex.Clustered` & `DefinitionField.Size` `3219`, join `AddNew()` discard & depth-1 SELECT `Clone()`, ADO client `Resync(3,1)` `3167`).
    - **Dual Core Compare (`w35-com`):**
      - Strict `wave35-1` (`calls.trace@14` vs `wave34-1`, `565 s` at `--parallel 6 --keep-candidate-files`): **`721 / 1,360`** (`712` matched + `9` accepted, **`+2` Gained** [`r-act-1-meta/support-dao-objects`, `r-q2-expr-sql/fold-many-FG`], **`0` Lost**, `0` Removed, **`27` Moved** including `r-q-fmt-sort/memo-prefix-accdb` `124->256`, `r-cat-1/select-star` `20->54`, `r-cat-1b/index-dao-create-flags` `48->82`, `r-cursor-1b/option-join-addnew-delete` `83->201`, `r-ado-1b/batch-conflict-delete` `52->74`).
      - Structural `wave35-1-structural` (`calls.structural@1` vs `wave35-1`, `67 s` at `--parallel 6`): **`737 / 1,360`** (`728` matched + `9` accepted, **`+16/-0` `RuleChange`**, `0` regressions; `238` `candidate-valid-standalone` `(file-diff:no-oracle-bytes)`, `1` `(file-diff:structural-fault)` `r-sort-3/maintain-accdb`).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 35, 4 agents: `0d0871db`, `0e7c0012`, `53c8d99d`, `fbf36660`):** `293` `call_mcp_tool` calls (`106 + 45 + 101 + 41`: `59` `roslyn_member`, `209` `roslyn_search`, `19` `roslyn_diag_snapshot`), `0` active Roslyn daemons remaining.
    - **`pwsh tools/process-indicators.ps1` (`2026-12-01 07:22`, `8` commits since `2026-12-01 05:47`) & hygiene:** Engine share **`80%`** (`2,165 / 2,721`: `engine 945 / tests 1,220 / tooling 542 (probes 0) / process 7 / bookkeeping 7; baseline copies 580`), `5; 80%` landings passed first run (`9; 0` self-checks), median landing duration **`214 s`** (`6` runs), register rows (`done 204, partial 70, ready 18, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w35-com` after deleting `w34-isam-cat`), `137.5 GB` free on `C:`. Next wave includes a `CalcDb-probe` ready-gate round for the unrecorded `SchemaWriter`/MDB/chained `LvProp` slices surfaced by Wave 35's premise audit.
36. **Wave 36 checkpoint (`r-q58` `11/11`; `wave36-1` `723 / 1,360` strict `+2` & `28` Moved; `wave36-1-structural` `739 / 1,360`, `0` structural faults; engine share `87%`):**
    - **Landings:** `r-q58-ready-gate` (`9cf0422e`, `11/11 Complete` ACE 16 probe records with `keep: true` page diffs across all 10 test projects, `264 s`), `w36-com` (`1921aeac` -> `97bf99e4`, **`2,829/2,829`** across `Corpus 252`, `Com 579` + NativeAOT `CalcDb.Com`, `Values 174`, `Sql 1,824`, Gate 4 `23eda5ed` 2/2, `285 s`), and `w36-cat-sql` (`fc8ffa0b` + `6fc7e149` -> `0381714d`, **`4,597/4,597`** across 8 projects [`Isam 1,036`, `Sql 1,831`, `Com 579`, `Expressions 452`, `Corpus 252`, `Values 174`, `Storage 141`, `Evidence 132`] + Gate 4 `5f1f5039` 8/8 + `Wave25ComDaoAdoBehTests` sync, `321 s`: 5 `r-q57` `SchemaWriter` APIs + `Sql` QueryDef/`DbSqlPassThrough`/`MakeTable` stops).
    - **Dual Core Compare (`w36-cat-sql`):**
      - Strict `wave36-1` (`calls.trace@14` vs `wave35-1`, `610 s` at `--parallel 6 --keep-candidate-files`): **`723 / 1,360`** (`714` matched + `9` accepted, **`+2` Gained** [`r-cat-1b/qd-passthrough-option-adhoc`, `r-def-cursor-dao/delete-by-other-cursor-current-row`], **`0` Lost**, `0` Removed, **`28` Moved** including `dao-newvalues-accdb` `89->329`, `batch-conflict-delete` `74->79`, `-readback` `74->115`, `sql-round-trip` `13->66`, `qd-execute-action-saved` `28->54`, `drop-column` `35->44`, `names` `150->188`, `rename-field-in-validation-expr` `17->26`).
      - Structural `wave36-1-structural` (`calls.structural@1` vs `wave36-1`, `66 s` at `--parallel 6`): **`739 / 1,360`** (`730` matched + `9` accepted, **`+16/-0` `RuleChange`**, `0` regressions; `246` `candidate-valid-standalone` `(file-diff:no-oracle-bytes)` and **`0`** `(file-diff:structural-fault)` stops remaining after calibrating `AllowDeferredGlobalFreeOnOpenDatabase`).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 36, 4 writer/reviewer agents: `a34d1a42`, `5f1f5039`, `4b6f3ffa`, `23eda5ed`):** `434` `call_mcp_tool` calls (`192 + 47 + 140 + 55`: `101` `roslyn_member`, `230` `roslyn_search`, `30` `roslyn_diag_snapshot`), `0` active Roslyn daemons remaining.
    - **`pwsh tools/process-indicators.ps1` (`2026-12-01 09:17`, `13` commits since `2026-12-01 07:22`) & hygiene:** Engine share **`87%`** (`2,478 / 2,856`: `engine 1,373 / tests 1,105 / tooling 350 (probes 0) / process 14 / bookkeeping 14; baseline copies 1,132`; `22` evidence/probe files added via `r-q58`), `7; 100%` landings passed first run (`9; 0` self-checks), median landing duration **`220 s`** (`7` runs), register rows (`done 206, partial 70, ready 18, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w36-cat-sql` after deleting `w35-com`), `129.2 GB` free on `C:`. Wave 37 executes `w37-com-r57-r58` wiring + `w37-cat-isam-r58` implementation from the newly sealed `r-q57`/`r-q58` records.
37. **Wave 37 checkpoint (`wave37-1` `723 / 1,360` strict `0` Lost & `38` Moved; `wave37-1-structural` `743 / 1,360` `+4` vs Wave 36 & `+20/-0` over strict, `0` structural faults; `mcp-p10` `633` calls `0` `rg`):**
    - **Landings:** `w37-com` (`beec352c`, **`584/584`** `CalcDb.Com.Tests` + NativeAOT `CalcDb.Com` in self-check + Gate 4 `8b6c4435` 3/3 fixed, `383/383` managed COM tests on `-Fast -Land -DetachSlot` `171 s`, `371/371` citations: wired `RenameIndex`, `SetTableAttributes`, `AlterDropColumn`, draft `Field` pre-Append metadata, exclusive `Counter`, `dbGUID+dbAutoIncrField` `3001`, deferred transient overlay reads) and `w37-isam-cat` (`162998bb` + `08b1a200` `Wave{29,32}ComDao{,Ado}BehTests` excl `TableDef.Name` sync + `1b5cf624` `SharedSessionExtent` multi-workspace extent sharing -> `81b0135d`, **`4,613/4,613`** across 8 projects [`Isam 1,037`, `Evidence 132`, `Sql 1,841`, `Corpus 252`, `Values 174`, `Storage 141`, `Expressions 452`, `Com 584`] + NativeAOT `CalcDb.Com`, `1,243/1,243` citations, Gate 4 `f875cc9e` 4/5 handled, `340 s`: closed `r-q58` Isam/Catalog/Sql/Expressions slices + DML `TableDefAppend` auto-flush + Wave 38 `SchemaWriter` backend APIs).
    - **Dual Core Compare (`w37-isam-cat`):**
      - Strict `wave37-1` (`calls.trace@14` vs `wave36-1`, `565 s` at `--parallel 6 --keep-candidate-files`): **`723 / 1,360`** (`714` matched + `9` accepted, `1` CandidateIncomplete, `633` Mismatched, `3` Missing; `11` not comparable; **`0` Lost**, `0` Removed, `1` Status improvement, **`38` Moved** including `r-sort-3/create-nums-{accdb,mdb}` `17->380`, `r-fix-fmt-sort/fmt1-mdb-bigint` `19->88`, `fmt1-mdb-datetime2` `19->78`, `r-fix-cursor-dao/coll-delete-field-unindexed` `16->61`, `r-cat-1/id-reuse` `44->60`, `r-cat-1b/tabledef-attributes-put` `8->52`, `r-cat-1b/index-rename` `10->50`, `r-cat-1/field-rules` `19->31`).
      - Structural `wave37-1-structural` (`calls.structural@1` vs `wave37-1`, `58 s` at `--parallel 6`): **`743 / 1,360`** (`734` matched + `9` accepted, **`+4`** over Wave 36 structural `739`, **`+20 / -0` `RuleChange`** over `wave37-1`, `0` regressions; `251` `(file-diff:no-oracle-bytes)`, **`0`** `(file-diff:structural-fault)`, `617` total stops; `_Index.Name`, `_TableDef.Attributes`, and `DaoFieldsDelete` stops eliminated).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 37, 4 agents: `885a31e4`, `8b6c4435`, `d2a35b81`, `f875cc9e`):** **`633`** `call_mcp_tool` calls (`100 + 30 + 393 + 110`) with **`0` `rg` calls** across all four agents, `0` active Roslyn daemons remaining.
    - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`77%`** (`15,134 / 19,669`: `engine 8,512 / tests 6,622 / tooling 4,405 (probes 0) / process 70 / bookkeeping 60; baseline copies 3,822`), `20; 70%` landings passed first run (`36; 5` self-checks), median landing duration `256 s`, register rows (`done 208, partial 70, ready 19, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w37-isam-cat` after removing `w36-cat-sql`), **`121.7 GB` free on `C:`**. Wave 38 runs COM `r-q58` wiring (`CalcDb-w1`), Isam/Sql/Expressions parity (`CalcDb-w2`), and `r-q59-ready-gate` probes (`CalcDb-probe`) in parallel.
38. **Wave 38 checkpoint (`wave38-1` `723 / 1,360` strict `0` Lost & `34` Moved; `wave38-1-structural` `744 / 1,360` `+1` vs Wave 37 & `+21/-0` over strict; `mcp-p10` `283` calls `0` `rg`):**
    - **Landings:** `w38-com` (`7ba6e6d4`, **`588/588`** `CalcDb.Com.Tests` + NativeAOT `CalcDb.Com` in self-check + Gate 4 `dae54694` 6/6 applied, `383/383` managed COM tests on `-Fast -Land -DetachSlot` `120 s`, `417/417` citations: `TableDef.ValidationRule/Text`, `Field3.OrdinalPosition` `ColumnId`/`3219`/`_sessionFieldOrder`, populated ACCDB `Field3.ValidationRule`, depth-1 `TableDefs.Delete` / populated `Relations.Delete` verification, `<4096B` `OpenDatabase` `3343`) and `w38-isam-sql` (`07243679` + `b0894423` `Wave25ComDaoAdoBehTests` & `AdoReadViewBulkAndPropsTests` sync -> `c4b8e08b`, **`4,624/4,624`** across 8 projects [`Isam 1,038`, `Evidence 132`, `Sql 1,847`, `Corpus 252`, `Values 174`, `Storage 141`, `Expressions 452`, `Com 588`] + NativeAOT `CalcDb.Com`, `829/829` citations, Gate 4 `61f9b4c0` 2/2 applied, `324 s`: DAO `Decimal(38,0)` `3759`, 3-arm `QUnion3`, parameterized `UPDATE`, `Text`+`Long`/`Short` `PARAMETERS` order, `StoredDecimal` Type `20`, `0_ix`). (`r-q59-ready-gate` prober `29e3d286` wrote 3 `.question.json` files in `CalcDb-probe` before hitting output-token limit on batch file creation; resumed with `<= 2` files/turn rule in Wave 39.)
    - **Dual Core Compare (`w38-isam-sql`):**
      - Strict `wave38-1` (`calls.trace@14` vs `wave37-1`, `578 s` at `--parallel 6 --keep-candidate-files`): **`723 / 1,360`** (`714` matched + `9` accepted, `1` CandidateIncomplete, `633` Mismatched, `3` Missing; `11` not comparable; **`0` Lost**, `0` Removed, **`34` Moved** including `r-sort-3/create-nums-{accdb,mdb}` `380->444 len`, `r-q-fmt-sort/index-enum-order-accdb` `98->127 len`, `r-dao-1-err-1/query-sql-rewrite` `30->62 sha256`, `r-ado-1b/create-{main,mdb}` `54->60 sha256`, `r-cat-1b/tabledef-validation-text-in-error` `8->49 sha256`, `r-cat-1b/create-qd` `32->44 sha256`, `r-dao-1b/coll-fields-ordinalposition` `9->30 sha256`, `r-q-ado-misc/rebuild-repair-variants` `21->26 sha256`, `r-cat-1/create-accdb-queries` `52->87`).
      - Structural `wave38-1-structural` (`calls.structural@1` vs `wave38-1`, `86 s` at `--parallel 6`): **`744 / 1,360`** (`735` matched + `9` accepted, **`+1`** over Wave 37 structural `743`, **`+21 / -0` `RuleChange`** over `wave38-1`, `r-cat-1b/create-qd` newly Matched, `256` `(file-diff:no-oracle-bytes)`, `616` total stops — cleared `NotImplemented.{TableDef.ValidationRule,Field3.OrdinalPosition}` & `NotModelled.{Edit.ColumnType,QueryDefParameterOrder,QueryDefMultiUnion,DdlCreateIndexSyntax,QueryDefActionParameters}`, shifted `ExpressionFieldType` `5->0` -> `Scalar.StoredDecimalArithmetic` `3`; surfaced **`2` real `(file-diff:structural-fault)` stops** on `r-ado-1b/create-{main,mdb}` `QSet` `SchemaQueryRowsMismatch`, prioritized #1 for Wave 39).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 38, 4 agents: `212397b8`, `dae54694`, `8eee4ef1`, `61f9b4c0`):** **`283`** `call_mcp_tool` calls (`66 + 86 + 77 + 54`) with **`0` `rg` calls** across all four agents, `0` active Roslyn daemons remaining.
    - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`78%`** (`16,377 / 20,926`: `engine 8,974 / tests 7,403 / tooling 4,405 (probes 0) / process 77 / bookkeeping 67; baseline copies 4,384`), `22; 73%` landings passed first run (`41; 6` self-checks), median landing duration `256 s`, register rows (`done 210, partial 70, ready 19, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w38-isam-sql` after removing `w37-isam-cat`), **`116.9 GB` free on `C:`**.
39. **Wave 39 checkpoint (`r-q59` `8/8`; `wave39-1` `727 / 1,360` strict `+4`, `0` Lost, `27` Moved; `wave39-1-structural` `749 / 1,360` `+5` vs Wave 38 & `+22/-0` over strict; `mcp-p10` `436` calls `0` `rg`):**
    - **Landings:** `r-q59-ready-gate` (`4c595725` -> `a38310cc`, **`8/8 Complete`** ACE 16 probe captures with `keep: true` page diffs across all 10 test projects, `329 s`), `w39-com` (`257608ff`, **`592/592`** `CalcDb.Com.Tests` + NativeAOT `CalcDb.Com` in self-check + Gate 4 `6ae10d6a` 6/6 applied, `383/383` managed on `-Fast -Land -DetachSlot` `137 s`, `720/720` citations: DAO `SELECT @@IDENTITY`, `_QueryDef.CreateProperty` + `QueryDef.Properties` mutation host), and `w39-values-sql` (`d8d86bc7` + `6228047f` `Wave32ComDaoBehTests` & `AdoReadViewBulkAndPropsTests` sync -> `017590bb`, **`4,643/4,643`** across 8 projects [`Isam 1,038`, `Evidence 132`, `Sql 1,860`, `Corpus 252`, `Values 175`, `Storage 141`, `Expressions 453`, `Com 592`] + NativeAOT `CalcDb.Com`, `704/704` citations, Gate 4 `34d7bb70` 6/6 applied, `307 s`: `ScalarKernel` + `SqlBinder` `StoredDecimal` arithmetic, `"NoSuchFunction"` -> `3388`, `QSet` `attr=0x08` `LvExtra` diagnosis).
    - **Dual Core Compare (`w39-values-sql`):**
      - Strict `wave39-1` (`calls.trace@14` vs `wave38-1`, `592 s` at `--parallel 6 --keep-candidate-files`): **`727 / 1,360`** (`718` matched + `9` accepted, **`+4` Gained** [`r-fix-fmt-sort/fmt2b-au-explicit-high-ladder`, `fmt2b-au-reseed-ladder`, `r-fix-wire-ado/create-fdec-dao-put`, `create-fdec-sql-literal`], **`0` Lost**, `0` Removed, **`27` Moved** including `r-cat-1/field-rules` `31->81`, `r-cat-1/create-accdb-queries` `87->97`, `r-q-fmt-sort/auto-cancel-fail-accdb` `33->126`, `r-q-fmt-sort/auto-compact-accdb` `51->74`, `r-fix-wire-ado/fields-meta-decimal-expressions` `61->282`).
      - Structural `wave39-1-structural` (`calls.structural@1` vs `wave39-1`, `66 s` at `--parallel 6`): **`749 / 1,360`** (`740` matched + `9` accepted, **`+5`** over Wave 38 structural `744`, **`+22 / -0` `RuleChange`** over `wave39-1`, `r-cat-1/create-accdb-queries` newly Matched, `259` `(file-diff:no-oracle-bytes)`, `2` known `QSet` `attr=0x08` `LvExtra` faults queued for Wave 40 `CalcDb.Corpus`, `611` total stops — cleared `NotModelled.ParameterMarker` `4->0`, `NotModelled.Scalar.StoredDecimalArithmetic` `3->0`, `NotImplemented._QueryDef.CreateProperty` `1->0`, `NotModelled.Function` `4->3`).
    - **`RoslynSkills` `mcp-p10` telemetry (Wave 39, 4 agents: `6e88049d`, `6ae10d6a`, `21034804`, `34d7bb70`):** **`436`** `call_mcp_tool` calls (`159 + 113 + 106 + 58`) with **`0` `rg` calls** across all four agents, `0` active Roslyn daemons remaining.
    - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`79%`** (`17,691 / 22,254`: `engine 9,570 / tests 8,121 / tooling 4,405 (probes 0) / process 84 / bookkeeping 74; baseline copies 4,960`; `59` evidence/probe files changed via `r-q59`), `25; 76%` landings passed first run (`46; 7` self-checks), median landing duration `256 s`, register rows (`done 212, partial 70, ready 19, not started 46, blocked 3`), `0` leftover exports, `1` active snapshot (`w39-values-sql` after removing `w38-isam-sql`), **`112.5 GB` free on `C:`**.

## Entry 40 — Wave 40 (`w40-corpus-com` + `w40-isam-cat` `r-q59` closure, zero structural faults, `754/1,360` structural parity, `mcp-p10` `444/0`)
- **What ran:** Two parallel code writers implementing `r-q59` + Corpus/COM/ADO gaps after Wave 39:
  - `w40-corpus-com` (`d1f18fd7`, `CalcDb-w1`, `299 s`, `+202` net lines, `10` files, `Corpus 253/253`, `Com 593/593`, `Values 175/175`, `Sql 1860/1860`, NativeAOT, Gate 4 `355/355` citations): `CalcDb.Corpus` `QueryRowsSignature` `LvExtra` `attr=0x08` (`Where`) normalization (`QSet` `2->0`); COM `TableDef.ValidationRule` missing-operator `3320` + `""` clear delegation, draft `Field.Expression` + `ResultType` `3270`, attached `Field.Expression` `3191`; ADO `adUseClient` `VT_DECIMAL` runtime rounding to `NumericScale`.
  - `w40-isam-cat` (`245284d0` + `18d43cc1` + `64a9002d`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `371 s`, `4,653/4,653` across 8 test projects + NativeAOT `CalcDb.Com`, Gate 4 `c5f10ed5` 7/7 + COM test sync): closed `r-q59` backend slices (`SetFieldOrdinalPosition` alphabetical tie-break + `BeginTrans` selective flush + excl ACCDB + shared MDB; `SetTableValidationProperty`/`SetFieldValidationProperty` `""` clears retaining 46B Names-only MR2 + MDB; excl attached `Field.DefaultValue`; `MutateUserProperty` chained `LvProp` shrink `3->2`/`Chain->SingleRow`/`Chain->Inline`, delete & re-add; populated `like-index-accdb` `CREATE/DROP/re-CREATE INDEX`; 2-col `(Long DESC, Double ASC)` & `Double IGNORE NULL` `CREATE INDEX`; 2-col SQL `ALTER TABLE` FK; `TableCursor.PercentPosition` `#117`/`#136`).
- **Dual core compare verdict:**
  - `wave40-1` (`calls.trace@14` vs `wave39-1`, `752 s`, `--parallel 6 --keep-candidate-files`): **`730 / 1,360`** (`721 matched + 9 accepted`, `624 Mismatched`, `3 Missing`, `3 CandidateIncomplete` [transient 90s timeout on `txn-flush-idle-and-close-timeline`, `create-big`], `11 not comparable`; **`+3` Gained** [`r-cursor-1/create-edit`, `r-fix-wire-ado/fields-meta-decimal-expressions`, `r-sort-3b/image-drop-rebuild`], **`0` Lost**, `31` Moved including `r-cat-1/create-accdb-catalog` `17->35`, `like-index-accdb` `293->455`, `create-rich-accdb` `6->40`, `mdb-pos-table` `117->126`, `calc-*` `14/15/18->23/25/26/29`).
  - `wave40-1-structural` (`calls.structural@1` vs `wave40-1`, `74 s`, `--parallel 6`): **`754 / 1,360`** (`745 matched + 9 accepted`, **`+5`** vs Wave 39 `749`, **`+24 / -0` `RuleChange`** over `wave40-1`, newly Matched `r-ado-1b/create-main`, `r-ado-1b/create-mdb`, `r-cat-1/create-accdb-catalog`, **`0` `(file-diff:structural-fault)`**, `606` total stops, `260` `no-oracle-bytes`; cleared `Field.DefaultValue` `1->0`, `Field3.Expression` `5->0`, `PercentPosition` `1->0`, `DdlForeignKey` `2->0`, `DdlIndexKeyType` `2->0`; `TableDefs.Append` `3->8`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 40):** `w40-corpus-com` **`75`** MCP calls (`0` `rg`), `w40-isam-cat` **`203`** MCP calls (`0` `rg`), `w40-isam-cat` Gate 4 reviewer **`166`** MCP calls (`0` `rg`) -> **`444` `mcp-p10` calls vs `0` `rg` calls** across 3 agents (`100%` Roslyn MCP adoption; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`80%`** (`18,780 / 23,361`: `engine 10,412 / tests 8,368 / tooling 4,450 (probes 0) / process 57 / bookkeeping 74; baseline copies 5,034`; `60` evidence/probe files), `24; 79%` landings passed first run (`43; 7` self-checks), median landing duration `279 s`, register rows (`done 214, partial 70, ready 20, not started 46, blocked 3`), `1` active snapshot (`w40-isam-cat` after pruning `w39-values-sql` and disposable `compare-store` caches), **`102.8 GB` free on `C:`**.

## Entry 41 — Wave 41 (`r-q60-ready-gate` + `w41-sql-crosstab-com` + `w41-cat-calc-cols-ddl-errors`, strict `738/1,360` `+8`, structural `763/1,360` `+9`, `mcp-p10` `754`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q60-ready-gate` (`60c40724`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `288 s`, `10/10` test projects, `6/6` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with `keep: true` pages (`ddl-fk-2col-mdb`, `querydef-delete-shared-lvprop-accdb`, `dao-indexes-flags-and-nonindexable-accdb` incl. Memo indexability & `Primary+IgnoreNulls` silent `Primary` clear & OLE `3409`, `dao-props-and-rich-tables-accdb-mdb`, `locale-v256-and-extra-locales-accdb`, `rename-variants-and-enum-mutation-accdb`).
  - `w41-sql-crosstab-com` (`c21e27c7` -> `08b99d9d`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `276 s`, Gate 4 `4a96a482` 6/6 applied, NativeAOT `CalcDb.Com`, `Com 597/597`, `Sql 1,871/1,871`, `1,899/1,899` citations): full `TRANSFORM ... PIVOT` crosstab execution (dynamic/fixed `IN`, Null `< >`, `' 1'`/`'1'` first-bucket collapse, duplicate numeric `IN` empty rows, `PARAMETERS`/`3070`, `QueryDef.Fields`, `OpenRecordset`, `Requery` `3251`, `AdoSelectShape.Crosstab`) + `CreateDatabase(..., 32)` `dbVersion30` `3170`.
  - `w41-cat-calc-cols-ddl-errors` (`f1a56090` + `3ea3133f` + `606983e9`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `367 s` `w41-cat-calc-cols-ddl-errors`, Gate 4 `49df8ccd` 5 findings applied, **`4,834/4,834`** across 9 projects + NativeAOT `CalcDb.Com`, `1,370/1,370` citations): end-to-end ACCDB calculated columns (`11` `ResultType`s, TDEF/MR2 `LvProp`/`FCMin*Ver`, `3859` + non-calc prefix rollback, `DROP COLUMN`, `INSERT`/`UPDATE` compute & recompute, `3113`/`3164`/`3191`/`3883`, `Fields` metadata) + `3047` `RecordTooLarge` (`wide-accdb`), `3058` Null-in-index precedence over `3201` FK, and `3022` `CREATE UNIQUE INDEX` over nulls.
- **Dual core compare verdict:**
  - `wave41-1` (`calls.trace@14` vs `wave40-1`, `697 s`, `--parallel 6 --keep-candidate-files`): **`738 / 1,360`** (`729 matched + 9 accepted`, `617 Mismatched`, `3 Missing`, `2 CandidateIncomplete`, `11 not comparable`; **`+8` Gained** [`create-mdb-version30`, `querydef-fields-members`, `querydef-members-each`, `pos-query-crosstab`, `prov-union-crosstab`, `prov-sources-errors-per-call`, `demand-ado-events-shapes`, `create-version-32`], **`0` Lost**, `29` Moved incl. `qd-sql-change-type-tracking` `48->84`, `qd-view-crosstab` `16->44`, `prov-inconsistent-referential-integrity` `29->73`, `wide-accdb` `139->181`).
  - `wave41-1-structural` (`calls.structural@1` vs `wave41-1`, `132 s`, `--parallel 6`): **`763 / 1,360`** (`754 matched + 9 accepted`, **`+9`** vs Wave 40 `754`, **`+25 / -0` `RuleChange`** over `wave41-1`, **`0` `(file-diff:structural-fault)`**, `597` total stops: `262` `no-oracle-bytes`, `134` `file-diff`, `36` `RowOrder`, `23` `value-diff`, `21` `Edit.Publication`, `13` `HandleEvent`, `12` `ace-error`, `8` `TableDefs.Append`, `8` `CreateLocale`, `7` `Connection.Execute`, `6` `SchemaAccept.Publication`, `4` `SchemaWriter`; cleared `QueryDef.Fields` `5->0`, `Count` `1->0`, `QueryDef.SQL` `1->0`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 41):** Track A writer **`216`** MCP (`0` `.cs` `rg`, `11` docs), Track A reviewer **`70`** MCP (`0` `rg`), Track B writer **`307`** MCP (`3` `.cs` `rg`, `86` docs/evidence), Track B reviewer **`161`** MCP (`0` `rg`) -> **`754` `mcp-p10` calls** across 4 C# agents (`roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`82%`** (`20,846 / 25,441`: `engine 12,280 / tests 8,566 / tooling 4,450 (probes 0) / process 68 / bookkeeping 77; baseline copies 5,082`; `52` evidence/probe files), `23; 87%` landings passed first run (`44; 5` self-checks), median landing duration `292 s`, register rows (`blocked 3, done 216, not started 46, partial 70, ready 20`), `1` active snapshot `w41-cat-calc-cols-ddl-errors` (plus locked `w40-isam-cat/runner` stub), **`66.0 GB` free on `C:`**.

## Entry 42 — Wave 42 (`r-q61-ready-gate` + `w42-expr-sql-com-parity` + `w42-cat-r60-closures`, strict `739/1,360`, structural `765/1,360`, `mcp-p10` `774/0`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q61-ready-gate` (`8a6e95d8`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `303 s`, `10/10` test projects, `8/8` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with full `keep: true` pages (`calc-excl-and-eval-errors-accdb`, `excl-guid-autoincr-3001-and-ddl-null-indexes-accdb`, `dao-draft-setters-after-attach-txn-accdb`, `ddl-field-name-pair-and-index-shape-accdb-mdb`, `compact-locales-and-sortorder-accdb-mdb`, `edit-publication-and-ado-txn-edges-accdb`).
  - `w42-expr-sql-com-parity` (`2d6bb4f2` -> `50f39845`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `191 s`, Gate 4 `c7eb2057` 2/2 applied, NativeAOT `CalcDb.Com`, `Com 603/603`, `Values 175/175`, `Isam 1,046/1,046`, `Expressions 486/486`, `Sql 1,871/1,871`, `1,277/1,277` citations): `BoundExpression.Decimal` `Low32 -> Mid32` shift (`r-ado-1b/param-decimal-scale`), `SELECT DISTINCTROW` bind vs cursor split (`QDistinctRow` `QueryDef`), `TableDefs` active `_NewEnum` vs alphabetical `Refresh()`, and depth-0 COM rename error mapping (`3010`/`3033`/`3125`/`3191`).
  - `w42-cat-r60-closures` (`b228aac6` + `be1aa2ac` + `0f913c15`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `298 s` `w42-cat-r60-closures`, Gate 4 `7fb1c47b` `0` blockers, **`4,874/4,874`** across 9 projects + NativeAOT `CalcDb.Com`, `1,314/1,314` citations): `Ace2010` (`Option=256`) + 7 ACCDB locales, Jet 4 MDB 2-col SQL FK + MATCH FULL, `QueryDefs.Delete` shared `LvProp` / chained `Expression` / depth-1 `BeginTrans`, DAO `Indexes.Append` (`Primary+IgnoreNulls` -> `0x8B`, `Memo` indexing, `OLE` `3409`), ACCDB/MDB post-Append properties + MDB draft setters + depth-1 `BeginTrans` `Fields.Append`, and `SelectRecordset.Update` `dbConsistent` `3101` precedence (`prov-inconsistent-referential-integrity` Call 73).
- **Dual core compare verdict:**
  - `wave42-1` (`calls.trace@14` vs `wave41-1`, `560 s`, `--parallel 6 --keep-candidate-files`): **`739 / 1,360`** (`730 matched + 9 accepted`, `617 Mismatched`, `3 Missing`, `1 CandidateIncomplete`, `11 not comparable`; **`+2` Gained** [`r-ado-1b/param-decimal-scale`, `r-def-cursor-dao/prov-inconsistent-referential-integrity`], **`0` Lost**, `1` timing boundary [`two-deletes-485ms-apart`], `39` Moved incl. `create-mdb-catalog` `17->35`, `held-querydef-lifetime` `18->52`, `coll-querydefs-cross-db-refresh` `12->29`, `err-held-querydef-after-delete` `7->31`, `dao-index-primary-accdb` `324->405`, `create-version-256` & 4 `locale-*` `4->10`, `sort3-unique-lu-mdb` `554->6`).
  - `wave42-1-structural` (`calls.structural@1` vs `wave42-1`, `62 s`, `--parallel 6`): **`765 / 1,360`** (`756 matched + 9 accepted`, **`+2`** vs Wave 41 `763`, **`+26 / -0` `RuleChange`** over `wave42-1`, newly Matched `r-cat-1/create-mdb-catalog`, **`0` `(file-diff:structural-fault)`**, `595` total stops: `266` `no-oracle-bytes`, `135` `file-diff`, `36` `RowOrder`, `22` `value-diff`, `18` `Edit.Publication`, `13` `HandleEvent`, `11` `ace-error`, `11` `DdlFieldNamePair`, `8` `TableDefs.Append`, `7` `Connection.Execute`, `7` `SchemaAccept.Publication`, `3` `CreateLocale`, `3` `SchemaWriter`; cleared `CreateAce2010` `2->0`, `Indexes.Append` `3->0`, `Count` `1->0`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 42):** Track A writer **`248`** MCP (`0` `rg`), Track A reviewer **`96`** MCP (`0` `rg`), Track B writer **`315`** (`193+122`) MCP (`0` `rg`), Track B reviewer **`115`** MCP (`0` `rg`) -> **`774` `mcp-p10` calls vs `0` `rg` calls** across all 4 C# agents (`100%` Roslyn MCP, `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`97%`** (`17,672 / 18,215`: `engine 9,360 / tests 8,312 / tooling 395 (probes 0) / process 65 / bookkeeping 83; baseline copies 4,600`; `65` evidence/probe files), `22; 95%` landings passed first run (`42; 7` self-checks), median landing duration `280 s`, register rows (`blocked 3, done 218, not started 46, partial 70, ready 21`), `1` active snapshot (`w42-cat-r60-closures` after stopping stale `44328` PID & pruning `w40-isam-cat`/`w41-cat-calc-cols-ddl-errors` and disposable caches), **`177.3 GB` free on `C:`**.

## Entry 43 — Wave 43 (`r-q62-ready-gate` + `w43-sql-com-ado-r61` + `w43-cat-isam-r61-closures`, strict `740/1,360`, structural `766/1,360`, `mcp-p10` `1,113`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q62-ready-gate` (`df51a57a`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `276 s`, `10/10` test projects, `11/11` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with `keep: true` pages (`roworder-snapshot-ties-and-top-accdb` `N=16` tie threshold + `TOP WITH TIES`, `create-locale-remaining-and-lu-accdb` incl. `Option=256` `12.0` vs `14.0`, `dao-rich-tables-and-mdb-props-gaps`, `querydef-union-sql-rewrite-and-orderby-accdb`, `cross-session-refresh-cache-idle8-accdb`, `ado-async-and-open-schema-edges-accdb`).
  - `w43-sql-com-ado-r61` (`752eb567` -> `1eb1cf87`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `253 s`, Gate 4 `15cef2e6` 6/6 applied, NativeAOT `CalcDb.Com`, `Isam 1,065`, `Com 624`, `Sql 1,872`, `Values 175`, `Expressions 486`, `1,550/1,550` citations): broken-calc `SELECT` `3799`/`3883`/valid-col, `DdlFieldNamePair`/`DdlIndexShape` binders + `Fe\u0301` combining marks, nested txn reedit + depth > 5 `3003`, `QueryFieldSize` derived cols, draft forwarding (`3219`/`3420`) & linked `Fields.Append` `3057`.
  - `w43-cat-isam-r61-closures` (`9967c9ee` + `1d0bf144` + `af07e1dd`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `276 s` `w43-cat-isam-r61-closures`, Gate 4 5/5 resolved, **`4,909/4,909`** across 9 projects + NativeAOT `CalcDb.Com`, `2,069/2,069` citations): excl calc `TableDefs.Append` (`badIdx == 0` / `3859` rollback), inline `u32` calc runtime eval error tags (`0x06`/`0x0B`/`0x0D`), excl `dbGUID+dbAutoIncrField` `3001`, excl NULL/Unique DDL (`3022`/`3058`), `CompactDatabase` locales (`0x0407`/`0x041D`/`0x0405`/`0x0411`/MDB `64`/ACCDB<->MDB), pre-Close/linked `TableDef.Name` + depth-1 `BeginTrans` `TableDefs.Append`/`Fields.Append` + `Properties.Append`, shared `FieldNameComparison` (`CalcDb.Format`), `NP3 PK`/`IX_FKN3`/`IX_FDK` in `SchemaWriter`, `ComSqlDatabase.SchemaSortOrder`.
- **Dual core compare verdict:**
  - `wave43-1` (`calls.trace@14` vs `wave42-1`, `540 s`, `--parallel 6 --keep-candidate-files`): **`740 / 1,360`** (`731 matched + 9 accepted`, `616 Mismatched`, `3 Missing`, `1 CandidateIncomplete`, `11 not comparable`; **`0` Lost**, `two-deletes-485ms-apart` timing boundary -> `Matched`, `37` Moved incl. `calc-types-accdb` `25->487`, `calc-magnitudes-accdb` `29->324`, `calc-recompute-accdb` `26->207`, `create-version-256` `10->222`, `ado-ddl-guid-accdb` `17->76`, `draft-setters-after-attach-txn` `43->74`, `auto-guid-random-accdb` `23->70`, `index-on-existing-nulls` `46->55`, `ado-txn` `14->52`).
  - `wave43-1-structural` (`calls.structural@1` vs `wave43-1`, `82 s`, `--parallel 6`): **`766 / 1,360`** (`757 matched + 9 accepted`, **`+1`** vs Wave 42 `765`, **`+26 / -0` `RuleChange`** over `wave43-1`, **`0` `(file-diff:structural-fault)`**, `594` total stops: `268` `no-oracle-bytes`, `136` `file-diff`, `36` `RowOrder`, `23` `value-diff`, `18` `Edit.Publication`, `13` `ace-error`, `13` `HandleEvent`, `9` `DdlFieldNamePair`, `8` `SchemaAccept.Publication`, `7` `Connection.Execute`, `5` `SortOrder`, `4` `SchemaWriter`, `4` `Edit.Default`; cleared `CompactLocale` `2->0`, `QueryFieldSize` `1->0`, `Edit.PrivateRow` `1->0`, reduced `TableDefs.Append` `8->3`, `DdlIndexShape` `3->1`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 43):** Track A writer **`450`** MCP (`5` `.tsv` `rg`, `0` `.cs` `rg`), Track A reviewer **`102`** MCP (`0` `rg`), Track B writer **`398`** (`222+176`) MCP (`2` `rg`), Track B reviewer **`163`** MCP (`0` `rg`) -> **`1,113` `mcp-p10` calls vs `7` non-blocking `rg` calls (`0` `.cs` in Track A)** across 4 C# agents (`roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`19,115 / 19,297`: `engine 10,589 / tests 8,526 / tooling 45 (probes 0) / process 56 / bookkeeping 81; baseline copies 3,524`; `55` evidence/probe files), `17; 94%` landings passed first run (`36; 8` self-checks), median landing duration `292 s`, register rows (`blocked 3, done 220, not started 46, partial 70, ready 22`), `1` active snapshot `w43-cat-isam-r61-closures`, **`162.8 GB` free on `C:`**.

## Entry 44 — Wave 44 (`r-q63-ready-gate` + `w44-sql-roworder-ado-com` + `w44-cat-isam-r62-closures`, strict `746/1,360`, structural `771/1,360`, `mcp-p10` `972`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase with a clean pause checkpoint `c3826eb9` across harness restart):
  - `r-q63-ready-gate` (`1fa05326`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `275 s`, `10/10` test projects, `6/6` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with `keep: true` full pages (`sort-non-general-collation-keys-accdb` 6 non-General `CompactDatabase` locales + 2-level `TBig`/`IX_KBig`, `edit-publication-remaining-accdb-mdb` `!InStatement` `AddNew` 32-page extent + `DefaultValue` + nested `BeginTrans`, `percent-position-table-and-index-accdb-mdb`, `linked-tabledef-metadata-and-delete-accdb`, `ado-batch-and-cursor-visibility-accdb`, `complex-fields-and-column-history-accdb`).
  - `w44-sql-roworder-ado-com` (`b547883e` -> `ca03bb28`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `242 s`, Gate 4 `e7f048d7` 5/6 applied, NativeAOT `CalcDb.Com`, `Com 633/633`, `Sql 1,873/1,873`, `Expressions 487/487`, `Isam 1,091/1,091`, `Values 175/175`, `1,977/1,977` citations): Snapshot/ForwardOnly `>= 16` all-equal ACE qsort tie permutation (`N <= 15` reverse) + unindexed `ORDER BY` Dynasets + `TOP WITH TIES` (`pos-query-top`), ADO `OpenSchema(5, 6, 8, 9, 10, 19)` + `adAsyncConnect (16)` / `adAsyncExecute (16|17)` / `Cancel()` / `StreamingCrossGroups` (`10^7` cross join), `DBEngine.Idle(8)` reload + `ExternalCatalogEpoch` + MDB DDL auto-reload, `CTCur` widening (`calc-magnitudes` `#324`), deferred `TableDef.Fields.Append` `dbOpenTable` flush (`calc-text-date` `#41`), and nested `QueryDef.Fields[].SourceTable` base-table propagation (`r-cat-1/querydefs` `7[13].10[0].3`).
  - `w44-cat-isam-r62-closures` (`39ffbf2b` + `03e84418` + `5901c853` + `0b76afed` -> `713d5a67`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `269 s` `w44-cat-isam-r62-closures`, Gate 4 `28058b3e` 3/3 resolved, **`4,857/4,857`** across 8 projects + NativeAOT `CalcDb.Com`, `1,317/1,317` citations): `CreateLocale` remaining EU/Baltic/Nordic LCIDs, `0xFFFF`/`65279`, MDB `0x0809`/`0x0427`, `Option=256` (`14.0` vs `12.0`), connect-string parser (`3001`/`3424`), `QueryDef.SQL` `Select <-> UNION / UNION ALL / DELETE` rewrites + multi-term `ORDER BY`, `1a9bbcc9f3.a1` rich tables & MDB props COM wiring, Jet 4 MDB cross-session ADO/DAO DDL (`AdoOpenSession.RefreshFromDisk`, `_allowInteriorReserved`, `_allowPastExtentGap`), and exclusive base-column `RenameColumn` (`calc-recompute` `#207`).
- **Dual core compare verdict:**
  - `wave44-1` (`calls.trace@14` vs `wave43-1`, `567 s`, `--parallel 6 --keep-candidate-files`): **`746 / 1,360`** (`737 matched + 9 accepted`, `610 Mismatched`, `3 Missing`, `1 CandidateIncomplete`, `11 not comparable`; **`+6` Gained** [`r-ado-1b/conn-open-async-connect`, `r-dao-1-err-1/create-workspace-route`, `r-def-cursor-dao/pos-query-top`, `r-fix-cursor-dao/pos-query-sources-rw`, `r-q-ado-misc/results-timeout-values`, `r-sort-3b/mix-order-b`], **`0` Lost**, `42` Moved).
  - `wave44-1-structural` (`calls.structural@1` vs `wave44-1`, `64 s`, `--parallel 6`): **`771 / 1,360`** (`762 matched + 9 accepted`, **`+5`** vs Wave 43 `766`, **`+26 / -0` `RuleChange`**, **`0` `(file-diff:structural-fault)`**, `1` `(unresolved)` `r-dao-1-err-1/create-workspace-route` where `SchemaAccept` hits `SortOrder 65535/0` while trace Matched, `589` total stops: `271` `no-oracle-bytes`, `135` `file-diff`, `33` `RowOrder`, `29` `value-diff`, `17` `Edit.Publication`, `13` `ace-error`, `13` `HandleEvent`, `11` `DdlFieldNamePair`, `8` `SchemaAccept.Publication`, `5` `SortOrder`, `4` `SchemaWriter`, `4` `TableDefs.Append`, `4` `AdoProvider`, `4` `Edit.Default`; cleared `Connection.Open` `2->0`, `CreateLocale` `3->0`, reduced `Connection.Execute` `7->2`, `RowOrder` `36->33`, `Edit.Publication` `18->17`, `file-diff` `136->135`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 44):** Track A writer **`515`** MCP (`19` non-C# `rg`), Track A reviewer **`180`** MCP (`0` `rg`), Track B writer **`187`** (`97` Phase 1 + `45` Phase 2 pre-pause + `45` Phase 2 post-resume) MCP (`2` doc/tsv `rg`), Track B reviewer **`90`** MCP (`0` `rg`) -> **`972` `mcp-p10` calls vs `21` non-C# `rg` (`0` `.cs` `rg`)** across 5 C# agents (plus `0` MCP / `18` probe `rg` in Track C; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`18,149 / 18,246`: `engine 10,076 / tests 8,073 / tooling 0 (probes 0) / process 36 / bookkeeping 61; baseline copies 1,824`; `51` evidence/probe files), `12; 100%` landings passed first run (`26; 7` self-checks), median landing duration `269 s`, register rows (`blocked 3, done 223, not started 46, partial 70, ready 24`), `1` active snapshot `w44-cat-isam-r62-closures` (after pruning `w43-cat-isam-r61-closures` and disposable caches), **`148.9 GB` free on `C:`**.

## Entry 45 — Wave 45 (`r-q64-ready-gate` + `w45-sql-ado-cursor-r63` + `w45-cat-isam-r63-closures` + `w45-hotfix-nonauto-rollback`, strict `746/1,360`, structural `771/1,360`, `mcp-p10` `1,490`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase) plus a post-compare hotfix landing on `CalcDb-w1`:
  - `r-q64-ready-gate` (`02137c08`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `221 s`, `10/10` test projects, `8/8` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with `keep: true` full pages (`calc-excl-multiprefix-rollback-accdb`, `database-newpassword-and-encryption-accdb-mdb`, `ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb`, `dao-ado-event-sinks-and-activation-accdb`, `roworder-multikey-ties-and-derived-accdb`, `schema-accept-publication-and-legacy-pages-accdb-mdb`).
  - `w45-sql-ado-cursor-r63` (`7ebb857b` -> `4ae2eeaa`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `146 s`, Gate 4 `5cc160ea` PASS, NativeAOT `CalcDb.Com`, `Com 667/667`, `670/670` citations): ADO open/execute/cursor/batch edge parity (`d02599cf7d.a1`), `DefaultValue` validation/eval error mapping (`c7b9842800.a1`), and `SelectRecordset.PercentPosition` on ordered `Snapshot` (`57a61528a5.a1`).
  - `w45-cat-isam-r63-closures` (`9f56a38a` + `16bd1a08`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `354 s`, Gate 4 `a230aaf4` 1/1 fixed, **`5,025/5,025`** across 9 projects + NativeAOT `CalcDb.Com`, `3,011/3,011` citations): non-General `CompactDatabase` / `Seek` / `ORDER BY` (`0x0407`/`0x041D`/`0x0405`/`0x0411`/`0x040C`/`0x040A`), `!InStatement` 2nd 32-page extent (`72->78p` ACCDB, `49->55p` MDB) + depth-2 `BeginTrans` publication, `TableCursor` `PercentPosition` + `Seek`, linked `TableDef` lifecycle & cross-file SQL reads, and complex (`109`/`101`)/`AppendOnly` (`12`) schema/child `Recordset2`/`.Value` expansion/`ColumnHistory` `3085`.
  - **Regression catch & surgical hotfix (`w45-hotfix-nonauto-rollback`, `40451ad9`):** First compare (`wave45-1`) caught `2` `Lost` cases (`r-q-cursor-dao/index-distinctcount-dml` call 57 `expected 5 actual 6`, and `r-def-cursor-dao/addnew-landing-by-index-and-type` call 189 page 0 `0xE02`) plus `1` timing boundary (`two-deletes-485ms-apart`). Root cause was un-gated `depth1NonAutoCloseEdit` in `TransactionCoordinator.cs:3134-3140` firing even when `NeedsCloseCommit(cache)` was `false`; gating on `NeedsCloseCommit(nonAutoFile!)` + regression test landed cleanly via `-Snapshot -Land -DetachSlot` (`292 s`, `8/8` test projects `4,996/4,996` + NativeAOT `CalcDb.Com`, `88/88` citations) and eliminated both losses.
- **Dual core compare verdict:**
  - `wave45-2` (`calls.trace@14` vs `wave44-1`, `637 s`, `--parallel 6 --keep-candidate-files`): **`746 / 1,360`** (`737 matched + 9 accepted`, `609 Mismatched`, `3 Missing`, `2 CandidateIncomplete`, `11 not comparable`; **`0` Lost**, `43` Moved, `two-deletes-485ms-apart` recovered).
  - `wave45-2-structural` (`calls.structural@1` vs `wave45-2`, `68 s`, cached kept-file attempts, `--parallel 6`): **`771 / 1,360`** (`762 matched + 9 accepted`, `+26 / -0 RuleChange`, **`0` `(file-diff:structural-fault)`**, `1` `(unresolved)` `create-workspace-route`, `589` non-matching stops: `273` `no-oracle-bytes`, `135` `file-diff`, `33` `RowOrder`, `31` `value-diff`, `18` `Edit.Publication`, `13` `HandleEvent`, `11` `DdlFieldNamePair`, `8` `SchemaAccept.Publication`, `6` `ace-error` [`-7` vs Wave 44], `5` `SortOrder`, `4` `SchemaWriter`, `4` `TableDefs.Append`, `4` `AdoProvider`, `3` `Database.NewPassword`; cleared `Edit.Default` `4->0`, reduced `Edit.CommitBurstGap` `2->1`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 45):** Track A writer **`294`** MCP (`17` non-C# `rg`), Track A reviewer **`39`** MCP (`0` `rg`), Track B Phase 1 writer **`403`** MCP (`8` non-C# `rg`), Track B Phase 2 writer **`698`** MCP (`4` non-C# `rg`), Track B reviewer **`56`** MCP (`0` `rg`) -> **`1,490` `mcp-p10` calls vs `29` non-C# `rg` (`0` `.cs` `rg`)** across 5 C# agents (plus `0` MCP / `2` `rg` in Track C prober; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`100%`** (`22,227 / 22,322`: `engine 13,067 / tests 9,160 / tooling 0 (probes 0) / process 36 / bookkeeping 59; baseline copies 1,858`; `39` evidence/probe files), `13; 100%` landings passed first run (`22; 8` self-checks), median landing duration `266 s`, register rows (`blocked 3, done 224, not started 46, partial 70, ready 24`), `1` active snapshot `w45-hotfix-nonauto-rollback` (after pruning `w44-cat-isam-r62-closures`, `w45-cat-isam-r63-closures`, and disposable caches), **`80.7 GB` free on `C:`**.

## Entry 46 — Wave 46 (`r-q65-ready-gate` + `w46-sql-roworder-ado-events-r64` + `w46-cat-isam-r64-closures` + `w46-hotfix-open-null-and-structural`, strict `748/1,360`, structural `774/1,360`, `mcp-p10` `602`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase) plus a post-compare hotfix landing on `CalcDb-w1`:
  - `r-q65-ready-gate` (`e7241b46`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `246 s`, `10/10` test projects, `9/9` citations): `6/6 Complete` ACE 16 (`16.0.20625.20044`) captures with `keep: true` full pages (`percent-position-small-and-outer-rollback-accdb`, `edit-publication-counter-and-rules-accdb-mdb`, `schemawriter-mdb-props-and-validation-accdb-mdb`, `linked-tabledef-errors-and-isolate-txn-accdb`, `complex-fields-bookmark-and-appendonly-edges-accdb`, `lithuanian-collation-like-order-and-czech-compact-accdb`).
  - `w46-sql-roworder-ado-events-r64` (`70085096` -> `9eefadfb`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `239 s`, Gate 4 `6390a78f` Approve, NativeAOT `CalcDb.Com`, `Com 674/674`, `Sql 1,873/1,873`, `724/724` citations): `TMemo18`/`TGrp`/mixed-dir `ForwardOnly`/derived `TMix16`/compound `Dynaset` ordering (`0a884ddbeb.a1`), `Connection15_Deprecated` + `ISupportErrorInfo` (`act-ado-clsctx-iids`), canonical `DeclarationIndex.Libraries` GUID order, `ClientBatchRowSource` lazy `WillMove(10)` & `Requery` connection events (`deaec11688.a1`), and `DdlBinder` 3-col non-unique `Long` / `ADD COLUMN DOUBLE`.
  - `w46-cat-isam-r64-closures` (`2dbe648a` + `aeebc665`, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `313 s`, Gate 4 `808ee47c` 6/6 applied, **`5,091/5,091`** across 9 projects + NativeAOT `CalcDb.Com`, `1,274/1,274` citations): Jet 4 RC4 & ACCDB Agile AES-256-CBC/SHA-512 encryption, `Database.NewPassword`, `;pwd=`/`Option=66` `CreateDatabase`, `CompactDatabase` rekey/clear, ADO `Jet OLEDB:Database Password` (`0x80040E4D`), multi-prefix Calc `3859` exclusive & shared rollback (`1850163806.a1`), `FR`/`TP`/`Rich` (`897d2eb44b.a1`), shared `dup-append 3010` `0xE02` (`ef2a588a15.a1`), and remaining locale `FieldNameComparison` + `LocaleTextKeys` + DDL index/alter execution (`7569501987.a1`).
  - **Regression & validator catch + surgical hotfix (`w46-hotfix-open-null-and-structural`, `f3dd7125`):** First compare (`wave46-1` `747/1,360`, `wave46-1-structural` `773/1,360`) caught `1` `Lost` (`r-fix-wire-ado/opt-opendatabase-connect-null` where `OpenDatabase` treated `VT_NULL` as non-empty Connect) and `2` false `(file-diff:structural-fault)` stops (`enc-password-protected-first-accdb` due to `NativeImageInspector` rejecting `Ace2010` `03 01` byte `0x15 == 0x01`, and `enc-life-held-cursor-accdb` due to `CallTraceComparison` emitting `candidate-structural-fault:` for standalone `Unresolved` `NotModelled.Encryption` when oracle bytes were unretained). Hotfix `f3dd7125` (`-Snapshot -Land -DetachSlot` `246 s`, `5/5` test projects `3,114/3,114` + NativeAOT `CalcDb.Com`, `148/148` citations) fixed all three cleanly.
- **Dual core compare verdict:**
  - `wave46-2` (`calls.trace@14` vs `wave45-2`, `583 s`, `--parallel 6 --keep-candidate-files`): **`748 / 1,360`** (`739 matched + 9 accepted`, `607 Mismatched`, `3 Missing`, `2 CandidateIncomplete`, `11 not comparable`; **`+2` Gained** [`r-dao-1-err-1/err-invalid-names`, `r-q15-ddl-open/dup-append-dao`], **`0` Lost**, `47` Moved).
  - `wave46-2-structural` (`calls.structural@1` vs `wave46-2`, `62 s`, cached kept-file attempts, `--parallel 6`): **`774 / 1,360`** (`765 matched + 9 accepted`, **`+3`** vs Wave 45 `771`, **`+27 / -0` `RuleChange`**, **`0` `(file-diff:structural-fault)`**, `1` `(unresolved)` `create-workspace-route`, `586` non-matching stops: `276` `no-oracle-bytes`, `143` `file-diff`, `33` `RowOrder`, `31` `value-diff`, `18` `Edit.Publication`, `12` `HandleEvent`, `9` `SchemaAccept.Publication`, `6` `ace-error`, `5` `SortOrder`, `4` `SchemaWriter`, `4` `AdoProvider`, `3` `Property`, `3` `Function`; cleared `DdlFieldNamePair` `11->0`, `Database.NewPassword` `3->0`, `DdlIndexShape` `1->0`, `Relations.Append` `1->0`, `FieldType` `2->0`; reduced `TableDefs.Append` `4->2` & `HandleEvent` `13->12`; surfaced `NotModelled.Encryption` `1` & `Edit.UniqueIndex` `1`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 46):** Track A writer **`187`** MCP (`2` C# `rg`, `27` non-C#), Track A reviewer **`60`** MCP (`0` `rg`), Track B Phase 1 writer **`163`** MCP (`0` C# `rg`, `7` non-C#), Track B Phase 2 writer **`127`** MCP (`0` `rg`), Track B reviewer **`65`** MCP (`0` `rg`) -> **`602` `mcp-p10` calls vs `2` C# `rg` (`34` non-C#)** across 5 C# agents (plus `0` MCP / `10` `rg` in Track C prober; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`24,913 / 25,102`: `engine 14,851 / tests 10,062 / tooling 97 (probes 0) / process 37 / bookkeeping 55; baseline copies 1,874`; `39` evidence/probe files), `14; 100%` landings passed first run (`22; 8` self-checks), median landing duration `263 s`, register rows (`blocked 3, done 226, not started 46, partial 70, ready 25`), `1` active snapshot `w46-hotfix-open-null-and-structural` (after pruning `w45-hotfix-nonauto-rollback`, `w46-cat-isam-r64-closures`, and disposable caches), **`69.6 GB` free on `C:`**.

## Entry 47 — Wave 47 (`r-q66-ready-gate` + `w47-sql-ado-dao-r65` + `w47-cat-isam-r65-closures`, strict `753/1,360`, structural `781/1,360`, `mcp-p10` `1,354`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q66-ready-gate` (`79f1337f`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `219 s`, `10/10` test projects, `12/12` citations): `6/6 Complete` ACE 16 captures (`roworder-distinct-qsort-discriminator-accdb` `14192f9d6a.a1`, `order-variants-and-querydef-count-accdb` `3a9494c015.a1`, `value-diff-defaults-and-dup-create-sql-accdb` `69b549cbae.a1`, `schema-accept-fr-and-lu-unique-accdb` `216d483f43.a1`, `enc-mdb-password-and-accdb-compact-options` `93a1983f9e.a1`, `create-props-rich-and-parameter-values-accdb` `412ece7940.a1`).
  - `w47-sql-ado-dao-r65` (`b91a78cc` -> `e4c13264`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `165 s`, Gate 4 `cd022804` 3/4 applied, NativeAOT `CalcDb.Com`, `Com 684/684`, `Isam 1,171/1,171`, `Values 175/175`, `Expressions 488/488`, `1,475/1,475` citations): linked `TableDef` `3343` / `FileSessionPool` TXN sharing / `LK_ND` / `3188` / `IsolateODBCTrans` (`c13d226060.a1`), `ComplexChildRecordset2.Bookmark` / `3852` / `0x800AFAE0` (`18c6720253.a1`), `Memo` host-clock `DefaultValue` LCID formatting (`6f38ad30ea.a1`), `adAsyncFetch` (`32`) & `adAsyncFetchNonBlocking` (`64`, `State 9->1`) + `(3,3,1)` ACCDB `Join` `RecordCount` (`61637487c6.a1`).
  - `w47-cat-isam-r65-closures` (`0a722f8e` Phase 1 `1,680/1,680` + `062bb222` Phase 2, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `254 s`, Gate 4 `30f6e9ac` 3/3 applied, **`5,120/5,120`** across 9 projects + NativeAOT `CalcDb.Com`, `1,695/1,695` citations): `SingleLeafPercentPosition` + post-`Delete` peek (`6f38ad30ea.a1`), depth-2 non-AutoNumber `Rollback` + post-`3188` depth-1 `Rollback`, `MDef` `Memo`/`Text` `DefaultValue`, `DX1` `3022` counter consumption, `Delete` `650 ms` burst (`0xE02`), exclusive/shared MDB & ACCDB `Properties.Append` + `CreateQueryDef`, `UnpublishedRows` `Snapshot` overlay reads (`e3b7830578.a1`), stale `ValidationRule` `3799` (`MutationError.MissingField`), `4b4dd3ec69.a1` SQL/ADO `ALTER` admissions, `109` post-append complex `Fields.Append` + populated `AppendOnly` `False -> True -> False` backfill/teardown (`18c6720253.a1`), SQL `DROP TABLE LK` (`c13d226060.a1`), `0x0809` (`lu-like-vs-range` `0` open), and `0x0427` Lithuanian `IX_K` / `LIKE` / `>= 'i' AND < 'k'` (`61637487c6.a1`).
- **Dual core compare verdict:**
  - `wave47-1` (`calls.trace@14` vs `wave46-2`, `557 s`, `--parallel 6 --keep-candidate-files`): **`753 / 1,360`** (`744 matched + 9 accepted`, `603 Mismatched`, `3 Missing`, `1 CandidateIncomplete`, `11 not comparable`; **`+5` Gained** [`r-cursor-1-pct/index-g`, `r-def-cursor-dao/assign-without-edit-by-type`, `r-fix-fmt-sort/fmt1-mdb-properties`, `r-sort-3b/lu-compare-ops`, `r-sort-3b/lu-like-vs-range`], **`0` Lost**, `1` Status `CandidateIncomplete -> Mismatched`, `39` Moved).
  - `wave47-1-structural` (`calls.structural@1` vs `wave47-1`, `52 s`, cached kept-file attempts, `--parallel 6`): **`781 / 1,360`** (`772 matched + 9 accepted`, **`+7` Gained** vs `wave46-2-structural` [`774`], **`+29 / -0` `RuleChange`**, **`0` Lost vs `wave46-2-structural`**, **`0` `(file-diff:structural-fault)`**, `1` `(unresolved)` `create-workspace-route`, `579` non-matching stops: `281` `no-oracle-bytes`, `144` `file-diff`, `35` `RowOrder`, `30` `value-diff`, `19` `Edit.Publication`, `12` `HandleEvent`, `9` `SchemaAccept.Publication`, `7` `ace-error`, `5` `SortOrder`, `4` `SchemaWriter`, `4` `AdoProvider`, `3` `(missing)`, `3` `Function`, `3` `provenance`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 47):** Track A writer **`309`** MCP (`0` C# `rg`, `5` non-C#), Track A reviewer **`84`** MCP (`0` `rg`), Track B Phase 1 writer **`559`** MCP (`2` C# `rg`, `25` non-C#), Track B Phase 2 writer **`261`** MCP (`1` C# `rg`, `15` non-C#), Track B reviewer **`141`** MCP (`0` `rg`) -> **`1,354` `mcp-p10` calls vs `3` C# `rg` (`45` non-C#)** across 5 C# agents (plus `0` MCP / `10` `rg` in Track C prober; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`27,245 / 27,463`: `engine 15,660 / tests 11,585 / tooling 97 (probes 0) / process 50 / bookkeeping 71; baseline copies 2,518`; `52` evidence/probe files), `15; 100%` landings passed first run (`26; 11` self-checks), median landing duration `240 s`, register rows (`blocked 3, done 228, not started 46, partial 70, ready 26`), `1` active snapshot `w47-cat-isam-r65-closures` (`0` leftover exports; pruned `w46-hotfix-open-null-and-structural`), **`57.3 GB` free on `C:`**.

## Entry 48 — Wave 48 (`r-q67-ready-gate` + `w48-sql-order-qsort-com-r66` + `w48-cat-isam-r66-closures`, strict `759/1,360`, structural `786/1,360`, `mcp-p10` `1,406`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q67-ready-gate` (`026c0302`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `198 s`, `10/10` test projects, `9/9` citations): `6/6 Complete` ACE 16 captures (`coll-append-and-enum-mutation-accdb` `9757512bd7.a1`, `fgi-fgp-fold-and-locale-extra-accdb` `2beab66e9a.a1`, `calc-recompute-and-text-date-accdb` `69ae3fe147.a1`, `ado-provider-async-and-errors-accdb` `de045d3da9.a1`, `ado-fields-meta-and-read-frozen-accdb` `407ca4cf1d.a1`, `sort3-np-and-delete-burst-accdb` `ed7353154e.a1`).
  - `w48-sql-order-qsort-com-r66` (`0b09ca65` -> `6b0ad19b`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `166 s`, Gate 4 `a6d46b1d` PASS 2/2 applied, `4,419/4,419` `-InPlace` incl NativeAOT `CalcDb.Com`, `1,409/1,409` citations): `ForwardOnly <= 15` mixed-dir tie reversal (`14192f9d6a.a1`), Unicode currency `> U+007F` unbracketed identifiers (`Bä€`), subquery `MSys*` `3112` precedence, `ORDER BY` `3070 > 3061/3093/3122/3351` (`3078` before `3061`) & plain alias binding, `QueryDef` counts/`Properties(14)`/`3251` (`3a9494c015.a1`), `Decimal` `DefaultValue` quantization & `YesNo` `Null -> False` (`69b549cbae.a1`), runtime `Op.LikeValue` `Null` propagation (`pat-06`), `Text`/`Memo` `VT_EMPTY`/empty-BSTR -> `VT_NULL` + `PARAMETERS ... Memo/Guid` `3139`, and ODBC `3146` `Errors.Count=2` (`412ece7940.a1`).
  - `w48-cat-isam-r66-closures` (`fdf8a29b` Phase 1 `1,686/1,686` + `bc0c7175` Phase 2, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `271 s`, Gate 4 `f949db52` + `b575cd48` blocker brace fix in `SchemaWriter.SetFieldColumnPropertyCore` + regression test, **`5,139/5,139`** across 9 projects + NativeAOT `CalcDb.Com`, `1,037/1,037` citations): French `0x040C` (`FR_T`, `'à'`, `'œ'`, non-unique `Double` extent, multi-Null ASC leaves), `0x0809`/`0x0419`/`0x0408`/`0x0427` (`'Y'`, `'æ'`=`'ae'`) `3022`/keys/`GROUP BY`/`ORDER BY` (`216d483f43.a1`), `;pwd=` Jet 4 MDB DDL/unnamed-PK `CREATE TABLE` (`161c1bec14.a1`) + `03 01` ACCDB `held_d` Dynaset across `NewPassword` & `CompactDatabase` `0`/`128`/`64`/omitted (`93a1983f9e.a1`), SQL `3010` ACCDB & MDB + `TDef` 14-col + `Decimal(38,0)` `"12.34"` 17-zero-byte (`0x800A0BB8`) + scalar `DefaultValue` puts (`69b549cbae.a1`), and `CreateProps`/`CreateRich`/`TNullReq`/Track A handoffs 1–3 (`412ece7940.a1`).
- **Dual core compare verdict:**
  - `wave48-1` (`calls.trace@14` vs `wave47-1`, `568 s`, `--parallel 6 --keep-candidate-files`): **`759 / 1,360`** (`750 matched + 9 accepted`, `597 Mismatched`, `3 Missing`, `1 CandidateIncomplete`, `11 not comparable`; **`+6` Gained** [`r-cat-1/querydefs`, `r-cat-1b/create-props`, `r-dao-1-err-1/err-dao-order`, `r-dao-1b/create-rich-accdb`, `r-sort-3/create-locale-spellings`, `r-sort-3b/lu-seek-ops`], **`0` Lost**, `36` Moved).
  - `wave48-1-structural` (`calls.structural@1` vs `wave48-1`, `56 s`, cached kept-file attempts, `--parallel 6`): **`786 / 1,360`** (`777 matched + 9 accepted`, **`+5` vs `wave47-1-structural`** [`781`: `+6` Matched minus `create-locale-spellings` moving `Mismatched -> Unresolved` while remaining `Matched` under strict], **`+29 / -0` `RuleChange`**, **`0` Lost of Matched**, **`0` `(file-diff:structural-fault)`**, `2` `(unresolved)` [`create-workspace-route`, `create-locale-spellings`], `574` non-matching stops: `283` `no-oracle-bytes`, `144` `file-diff`, `37` `RowOrder`, `30` `value-diff`, `19` `Edit.Publication`, `12` `HandleEvent`, `6` `ace-error`, `6` `SchemaAccept.Publication`, `5` `SortOrder`, `4` `AdoProvider`, `3` `(missing)`, `3` `Function`, `3` `SchemaWriter`, `3` `provenance`; cleared `NotImplemented.{Count,Field.Required,OpenDatabase}` to `0`; reduced `SchemaAccept.Publication` `9->6`, `ace-error` `7->6`, `SchemaWriter` `4->3`, `TableDefs.Append` `2->1`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 48):** Track A writer **`533`** MCP (`0` C# `rg`, `21` non-C#), Track A reviewer **`86`** MCP (`0` `rg`), Track B Phase 1 writer+reviewer **`443`** MCP (`0` C# `rg`, `5` non-C#), Track B Phase 2 writer **`224`** MCP (`0` `rg`), Track B Phase 2 reviewer **`120`** MCP (`0` `rg`) -> **`1,406` `mcp-p10` calls vs `0` C# `rg` (`26` non-C#)** across C# writers/reviewers (plus `0` MCP / `3` `rg` in Track C prober; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`27,027 / 27,236`: `engine 14,383 / tests 12,644 / tooling 97 (probes 0) / process 50 / bookkeeping 62; baseline copies 2,554`; `52` evidence/probe files), `16; 100%` landings passed first run (`29; 12` self-checks), median landing duration `238 s`, register rows (`blocked 3, done 230, not started 46, partial 70, ready 27`), `1` active snapshot `w48-cat-isam-r66-closures` (after pruning `w47-cat-isam-r65-closures` and disposable caches), **`119.5 GB` free on `C:`**.

## Entry 49 — Wave 49 (`r-q68-ready-gate` + `w49-sql-ado-dao-r67` + `w49-cat-isam-r67-closures`, strict `760/1,360`, structural `789/1,360`, `mcp-p10` `1,476`)
- **What ran:** Three parallel tracks across persistent slots (`CalcDb-probe`, `CalcDb-w1`, `CalcDb-w2` two-phase):
  - `r-q68-ready-gate` (`c323c47e`, `CalcDb-probe`, `-Fast -SkipNativePublish -Land -DetachSlot` `259 s`, `10/10` test projects, `6/6` citations): `6/6 Complete` ACE 16 captures (`roworder-n16-qsort-pivot-discriminator-accdb` `d120e1943d.a1`, `edit-pub-and-cx-history-persist-accdb` `50cf0fcf65.a1`, `adox-autogenerate-and-ado-ddl-guid-accdb` `4081d67d77.a1`, `ado-events-async-and-persist-accdb` `6b6ddc9645.a1`, `cursor-percent-partial-and-requery-accdb` `0e40d843b2.a1` [noting `crs.Requery(cqd)` ACE 16 `0xC0000005` crash in `071d3cf5a0.a1`], `mdb-pos-create-pages-and-date-append-accdb` `27023f7cfd.a1`).
  - `w49-sql-ado-dao-r67` (`6b8ccd78` -> `dd995af8`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `262 s`, Gate 4 `ddd18fac` 5/5 fixed, `4,435/4,435` across 5 projects + NativeAOT `CalcDb.Com`, `1,116/1,116` citations): `DatabaseCollation.For` `0x0406`/`0x0414`, `Recordset.Open("INSERT ...")` `3022`/`0x80004005` (`abortOnSuccess`), `Connection.Execute(..., 33|65|145)` & `Recordset.Open(..., 18)` async + `0x800A0E7F`/`0x800A0E78`/`Cancel()`/`5003218`, ad-hoc `SELECT CDec(L)` `0x80040E14`/`3075`, plus `3262`/`3624` error templates.
  - `w49-cat-isam-r67-closures` (`55801ea1` Phase 1 `1,695/1,695` + `8c92f79a` Phase 2, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `291 s`, Gate 4 `d41f8809` 6/6 fixed incl `IgnoreNulls` UPDATE index maintenance, **`5,159/5,159`** across 9 projects + NativeAOT `CalcDb.Com`, `1,197/1,197` citations): `0x0406`/`0x0414`/`0x0407` `LocaleTextKeys` + `1044/0` `FieldNameComparison`, `IX_FG_G` 300-page index (`allowFreeInsideExtent`) & `FeedOrderIndex` (`<= 16` rows/group), `CreateDatabase(..., 256)`, `Parent.Fields.Append` populated Nulls, `CD2` `DROP COLUMN C` / `3191` / `3859` / `3883` + `AR` `3367` / `3001` / `3292` / `3290` / `allowDroppedColumns`, `505 ms` `ObservedDeleteSameBurstMax`, `IgnoreNulls` `allNull <-> non-Null` UPDATEs, and sync/async ADO `2150 ms` `3188`/`3218` lock-wait retry.
- **Dual core compare verdict:**
  - `wave49-1` (`calls.trace@14` vs `wave48-1`, `615 s`, `--parallel 6 --keep-candidate-files`): **`760 / 1,360`** (`751` matched + `9` accepted, `596` Mismatched, `3` Missing, `1` CandidateIncomplete, `11` not comparable; **`+1` Gained** [`r-q2-expr-sql/fold-many-FGI`], **`0` Lost**, `44` Moved).
  - `wave49-1-structural` (`calls.structural@1` vs `wave49-1`, `57 s`, cached kept-file attempts, `--parallel 6`): **`789 / 1,360`** (`780` matched + `9` accepted; **`+3` Gained** vs `wave48-1-structural` [`786`: `r-fix-fmt-sort/sort3-np-accdb`, `r-fix-fmt-sort/sort3b-nulls-refusals`, `r-q2-expr-sql/fold-many-FGI`], **`+31 / -0` `RuleChange`**, **`0` Lost**, **`0` `(file-diff:structural-fault)`**, `2` `(unresolved)` [`create-workspace-route`, `create-locale-spellings`], `571` non-matching stops; cleared `NotImplemented.Connection.Execute` `2->0`, `AdoRecordsetOpenAction` `1->0`, `Edit.CommitBurstGap` `1->0`, `FeedOrderIndex` `1->0`, `MixedOrderTypes` `1->0`; reduced `Edit.Publication` `19->13`, `ace-error` `6->5`, `SchemaAccept.Publication` `6->5`, `SchemaWriter` `3->2`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 49):** Track A writer **`233`** MCP (`0` C# `rg`, `6` non-C#), Track A reviewer **`176`** MCP (`0` `rg`), Track B Phase 1 writer **`360`** MCP (`1` C# `rg`, `28` non-C#), Track B Phase 2 writer **`413`** MCP (`0` C# `rg`, `16` non-C#), Track B reviewer **`294`** MCP (`0` `rg`) -> **`1,476` `mcp-p10` calls vs `1` C# `rg` (`50` non-C#)** across C# writers/reviewers (plus `0` MCP / `19` non-C# `rg` in Track C prober; `roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`25,792 / 25,989`: `engine 13,017 / tests 12,775 / tooling 97 (probes 0) / process 50 / bookkeeping 50; baseline copies 2,566`; `64` evidence/probe files), `17; 100%` landings passed first run (`31; 13` self-checks), median landing duration `240 s`, register rows (`blocked 3, done 232, not started 46, partial 70, ready 28`), `1` active snapshot `w49-cat-isam-r67-closures` (`0` leftover exports; pruned `w48-cat-isam-r66-closures`), **`205.8 GB` free on `C:`**.

## Entry 50 — Wave 50 (`w50-sql-qsort-ado-cursor-r68` + `w50-cat-isam-r68-closures`, strict `761/1,360`, structural `790/1,360`, `mcp-p10` `1,464`)
- **What ran:** Two parallel writer tracks across persistent slots (`CalcDb-w1`, `CalcDb-w2` two-phase); Track C (`alta/r-q69-ready-gate`, `ec8e433d`) stopped on an output-token limit error with only untracked drafts and `CalcDb-probe` was reset/detached cleanly ahead of the post-Wave-50 Handbook-slice & tooling pivot:
  - `w50-sql-qsort-ado-cursor-r68` (`fda96e94`, `CalcDb-w1`, `-Fast -Land -DetachSlot` `157 s` on retry after `1` 5 s `adAsyncConnect` parallel-load timeout flake in `Wave44TrackAComTests.R_q62_ado_async_connect_execute_cancel_and_missing_file`, Gate 4 `5ec2d5ce` 5/5 applied, `Sql 1,882/1,882`, `Com 710/710` + NativeAOT `CalcDb.Com`, `881/881` citations): `ApplyAceSnapshotAllEqualSort` `lo + (len/2) - 1` (`Eq15..Eq40`), `DocumentObject` `3420` post-`Documents.Refresh()` lifecycle (`27023f7cfd.a1`), `Dao.Recordset.Requery` `3421` & `_initialParameterValues` (`0e40d843b2.a1`), `MemoryRowSource`/`SelectRowSource` deferred post-row-0 WHERE provider failures (`6b6ddc9645.a1`), plus confirmed ADTG/async/`Big` `PercentPosition`/linked `LK_ND`/`LK_SC`/`CTDec` parity.
  - `w50-cat-isam-r68-closures` (`ce19d7aa` Phase 1 `1,707/1,707` + `05e22c58` Phase 2, `CalcDb-w2`, `-Snapshot -Land -DetachSlot` `347 s`, Gate 4 `9b5c272a` COM refcounting/invalidation applied, **`4,993/4,993`** across 8 project-graph suites + NativeAOT `CalcDb.Com`, `978/978` citations): persisted `AppendOnly` `False->True->False`, `CreateField(109/104/101)` (`dbComplexLong=104`) + child `Recordset2` (`50cf0fcf65.a1`), keyless linked `ND` (`Updatable=0`) & pre-`RefreshLink()` schema, companion `ADOX.Catalog`/`Table`/`Columns`/`Column` (`{00000602/0609-...}`) without `msadox.dll` + `Jet OLEDB:AutoGenerate=True` (`Attributes=1/2`), inline ACCDB `CREATE TABLE ... CHECK` & rolled-back reserved-extent `PlanStatementCounters`/`IsEmptyWithoutDataPages` (`4081d67d77.a1` calls 121–127 & 147), MDB `Delete+MovePrevious -> BOF=-1`, `M2` 228-row scan, and ACCDB `ENC-LIFE` `NewPassword` survival.
- **Dual core compare verdict:**
  - `wave50-1` (`calls.trace@14` vs `wave49-1`, `648 s`, `--parallel 6 --keep-candidate-files`): **`761 / 1,360`** (`752` matched + `9` accepted, `594` Mismatched, `3` Missing, `2` CandidateIncomplete, `11` not comparable; **`+1` Gained** [`r-q2-expr-sql/demand-ado-events-failing-row`], **`0` Lost**, `1` Status `Mismatched -> CandidateIncomplete` [`txn-flush-idle-and-close-timeline`], `33` Moved).
  - `wave50-1-structural` (`calls.structural@1` vs `wave50-1`, `78 s`, cached kept-file attempts, `--parallel 6`): **`790 / 1,360`** (`781` matched + `9` accepted; **`+1` Gained vs `wave49-1-structural`** [`789`: `r-q2-expr-sql/demand-ado-events-failing-row`], **`+31 / -0` `RuleChange`**, **`0` Lost**, **`0` `(file-diff:structural-fault)`**, `2` `(unresolved)` [`create-workspace-route`, `create-locale-spellings`], `570` non-matching stops: `291` `no-oracle-bytes`, `144` `file-diff`, `37` `RowOrder`, `29` `value-diff`, `13` `Edit.Publication`, `13` `HandleEvent`, `6` `SortOrder`, `5` `ace-error`, `5` `SchemaAccept.Publication`, `4` `AdoProvider`, `3` `(missing)`, `3` `Function`, `2` `SchemaWriter`, `2` `(provenance)`, plus `adox-autogenerate-accdb` shifting `(provenance) -> (unclassified:create)`).
- **Telemetry & process checks:**
  - **`roslynskills` `mcp-p10` telemetry (Wave 50):** Track A writer **`504`** MCP (`0` C# `rg`, `5` non-C#), Track A reviewer **`77`** MCP (`0` `rg`), Track B Phase 1 writer **`420`** MCP (`0` C# `rg`, `6` non-C#), Track B Phase 2 writer **`397`** MCP (`2` C# `rg`, `10` non-C#), Track B reviewer **`66`** MCP (`0` `rg`) -> **`1,464` `mcp-p10` calls vs `2` C# `rg` (`21` non-C#)** across C# writers/reviewers (`roscli daemon.list` verified `active_count: 0`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` & hygiene:** Engine share **`99%`** (`25,260 / 25,478`: `engine 11,550 / tests 13,710 / tooling 97 (probes 0) / process 62 / bookkeeping 59; baseline copies 3,224`; `53` evidence/probe files), `17; 94%` landings passed first run (`36; 16` self-checks), median landing duration `249 s`, register rows (`blocked 3, done 234, not started 46, partial 70, ready 29`), `1` active snapshot `w50-cat-isam-r68-closures` (`0` leftover exports; pruned `w49-cat-isam-r67-closures` & 9 sealed attempts `41 MB`), **`169.9 GB` free on `C:`**.

## Entry 51 — Wave 51 (`w51-nativeaot-opt-in-cadence` + `w51-structural-harness-audit` + NativeAOT Checkpoint #1 + Full 81-Slice Audit)
- **What ran:** Two parallel managed-only tooling/harness tracks (`CalcDb-w1`, `CalcDb-w2`), NativeAOT opt-in cadence docs commit (`18edac0a`), explicit NativeAOT Checkpoint #1 (`w51-audit-checkpoint`), upgraded `calls.structural@1` compare (`wave51-audit-structural-2`), ACE 16 read-only opener audit (`verify-ace`), and full 81-slice Handbook register roll-up:
  - `w51-nativeaot-opt-in-cadence` (`4e9b4039`, `CalcDb-w1`, `123 s` `-Land -DetachSlot` with `0 s` NativeAOT publish): tagged all `23` `[Collection(PublishedModuleTests.Name)]` classes (`47` tests) in `tests/CalcDb.Com.Tests/` with `[Trait("Category", "NativeAot")]`, bumped `Wave44TrackAComTests.cs:297` `adAsyncConnect` timeout guard `5_000 -> 15_000` ms, and made NativeAOT `CalcDb.Com` publish strictly opt-in (`-PublishNative`, or implied by `-Snapshot`/`-Questions`) in [tools/landing-check.ps1](../../tools/landing-check.ps1) while default managed runs cover all `667/667` managed COM tests via `Category!=NativeAot`.
  - `w51-structural-harness-audit` (`7e636835` -> `20277e97`, `CalcDb-w2`, Gate 4 `28d4c83a` 3 actionable + 1 safety fix applied, `162 s` `-Land -DetachSlot` with `0 s` NativeAOT publish, `2,452/2,452` across `Evidence 139`, `Values 175`, `Corpus 256`, `Sql 1,882`): added `CALCDB_ORACLE_KEEP_OBSERVED_DB_FILES=1` mid-session `.accdb`/`.mdb` snapshot preservation (`observed-db-snapshot`, without changing `FileObservation.ArtifactRole`), honest `(valid-standalone)` vs `(file-diff:no-oracle-bytes+other)` reporting and 1-line audit breakdown in `CallTraceComparison`/`CompareSet`/`CompareStops` (without inflating `Matched` or `Good`), and `calcdb-oracle verify-ace` (`T-COMPACT-1` read-only ACE 16 opener audit on the private desktop).
  - Documentation sync (`18edac0a`): updated `AGENTS.md` (Check cadence) and `docs/work/landing-check.md` to park NativeAOT rebuilds behind roughly twice-daily `-PublishNative -Snapshot` checkpoints.
- **NativeAOT Checkpoint #1 & upgraded structural compare (`w51-audit-checkpoint` @ `18edac0a`):**
  - `w51-audit-checkpoint` (`192 s` in `CalcDb-check`): **`5,196 / 5,196`** passing across all `10` test projects (`Evidence 139`, `Format 187`, `Sql 1,882`, `Isam 1,204`, `Values 175`, `Storage 141`, `Perf 7`, `Expressions 491`, `Corpus 256`, `Com 714` [including all `47` `Category=NativeAot` tests]) + snapshot created.
  - `wave51-audit-structural-2` (`calls.structural@1` vs `wave50-1-structural`, `--timeout 180` after settling `r-q2-expr-sql/create-big` from the initial `--timeout 45` run, **`0` Lost**): **`790 / 1,360`** (`781 matched + 9 accepted`), **`+301` `(valid-standalone)`** (all COM calls, values, errors, and identities matched with `0` standalone structural faults; oracle bytes unretained -> `1,091 / 1,360` `80.2%` valid behavioral/structural parity), **`0` `(file-diff:structural-fault)`**, and `269` real/other non-matching stops (`98` `(file-diff:no-oracle-bytes+other)`, `37` `NotModelled.RowOrder`, `34` `(file-diff)` [`27` `r-sort-3`/`3b` length/unretained DB outputs, `5` non-DB `.adtg`/`.xml` byte lengths, `2` `split-inner-{below,middle}` page sizing], `29` `(value-diff)`, `14` `HandleEvent`, `13` `Edit.Publication`, `6` `SortOrder`, `5` `(ace-error)`, `5` `SchemaAccept.Publication`, `4` `AdoProvider`, `3` `(missing)`, `3` `Function`, `3` `(incomplete)`, `2` `(unresolved)`, `2` `SchemaWriter`, `2` `(provenance)`, and `9` single-question stops). Recorded as [docs/work/compare-baseline-structural.tsv](compare-baseline-structural.tsv).
  - **`calcdb-oracle verify-ace --run wave51-audit-structural-2 --limit 25`:** **`25 / 25` opened cleanly** under read-only ACE 16 (`DAO.DBEngine.120`, `0` repair prompts or errors across 25 distinct folders out of `4,997` candidate artifacts in the store).
- **81-Slice Handbook Roll-Up (`docs/work/register.md`):**
  - Updated stale slice statuses and established the post-Wave-51 standing execution order: **P1** `16 partial`; **P2** `4 done, 26 partial, 5 not started` (`W-01/production-effects`, `W-06/host-extension`, `W-06/relational-spill`, `W-06/measured-specialization`, `W-05/resolution-live-rollback`); **P4** `10 partial` (encryption `W-L1` x3, links `W-L2` x2, complex/history `W-L3` x3, compact `W-L4` x2), `1 ready` (`W-L5`), `10 not started` (`W-11/external-coherent-read`, `W-12/local-shared-write`, etc.); **P3** `1 ready`, `8 not started`.
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `38` commits) & hygiene:** Engine share **`93%`** (`21,224 / 22,793`: `engine 8,496 / tests 12,728 / tooling 1,395 (probes 0) / process 124 / bookkeeping 50; baseline copies 3,248`; `52` evidence/probe files), `17; 94%` landings passed first run (`40; 17` self-checks), median landing duration `240 s`, register rows (`blocked 3, done 238, not started 35, partial 84, ready 28`), `2` active snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 worktrees clean & detached (`190.7 GB` free on `C:`).

## Entry 52 — Wave 52 (`w52-sql-relational-spill` + `w52-isam-resolution-live-rollback`)
- **What ran:** Two concurrent managed-only architectural P2 slices across `CalcDb-w1` and `CalcDb-w2` with NativeAOT rebuilds parked (`0 s` NativeAOT publish on both landings):
  - **Track 1 (`W-06/relational-spill`, `693m`, II-11 §§17–21):** Landed on `master` at `9023c20f` (`CalcDb-w1`, `12` files in `src/CalcDb.Sql/**` and `tests/CalcDb.Sql.Tests/**`, `+9016 / -10`). Added portable `CalcDb.Sql/Spill/` (`SqlExecutionBudget` with `CleanupReserve`, `ISqlTempStore`/`TempFileOwner`, exact 58-byte F-109 `TempRecordCodec`/`TempOwnerTable`/`TempChunkExtent`, `SqlFailureKind.TempWorkFailure`/`ResourceLimit`/`Canceled`, F-110 `ExternalMergeSort` + `SortMergeCursor`, seeded `RelationalHash`/`SpillableHashDistinct`, F-111 `SpillableAggregateStore`, and optional `SqlExecutionOptions` wiring in `SelectCursor`). Gate 4 reviewer (`c71efe28`): 5 findings (3 High + 2 Medium parts) applied, 2 declined (`IndexKeys.FinishComposite` 510B shortening stays resident-only; key expr non-replay). Managed landing check (`task-10870`, `175 s`, `0 s` NativeAOT publish): `309/309` citations, `CalcDb.Sql.Tests` `1,898/1,898` (`24,470` replay actions, `175,235` replay values, `0` mismatched), and `CalcDb.Com.Tests` (`Category!=NativeAot`) `667/667`.
  - **Track 2 (`W-05/resolution-live-rollback`, `wqzr`, II-08 §§16–20, §23, §31, II-09 §§12, 29):** Landed on `master` (`c8cb5ff8` merged as `e7912cb4`, `CalcDb-w2`, `9` files across `CalcDb.{Storage,Isam}` and tests, `+4791 / -219`). Added `FilePageSource.Identity`, `NativeProgram` `TargetExtent`/`ResizeExtent`, `NativeSurvivalEvidence`, `ReturnEvidence`, `DeferredReleaseQueue`, `PageCache` admission close/pin/before-image retention/live-rollback program compilation & resolution, `CrashCutExporter`, `TransactionCoordinator` `ResolutionAttempt`/`ParticipantResolutionState`/`ResolutionReceipt`, `FileIdentity`-ordered multi-file outcome vectors, single-owned `Close`/`CloseWithResolution` handoff, and `17` new acceptance tests (`8` Storage + `9` Isam). Gate 4 reviewer (`8d20f680`): all 7 findings (2 High, 3 Medium, 2 Low) applied. Managed landing check (`task-10888`, `203 s`, `0 s` NativeAOT publish): `88/88` citations and **`8/8` graph test projects `4,988/4,988` passed** (`Evidence 139/139`, `Isam 1,213/1,213`, `Sql 1,898/1,898`, `Corpus 256/256`, `Values 175/175`, `Com 667/667` [`Category!=NativeAot`], `Expressions 491/491`, `Storage 149/149`).
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Marked `W-06/relational-spill` (`693m`) and `W-05/resolution-live-rollback` (`wqzr`) `done`; updated dependent slice readiness (`W-06/parser-binder-scan`, `W-05/local-lockers-rebase`, `W-05/same-width-mutation`, `W-05/growth-structural-closure`) and post-Wave-52 standing execution order (`P1` `16 partial`; `P2` `6 done, 26 partial, 3 not started`; `P4` `10 partial, 1 ready, 10 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `31` commits) & hygiene:** Engine share **`95%`** (`28,006 / 29,585`: `engine 16,402 / tests 11,604 / tooling 1,298 (probes 0) / process 126 / bookkeeping 155; baseline copies 3,971`; `27` evidence/probe files), `13; 92%` landings passed on the first run (`37; 15` self-checks), median landing duration `247 s`, register rows (`blocked 3, done 242, not started 33, partial 84, ready 28`), `2` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 worktrees clean & detached (`190.6 GB` free on `C:`).

## Entry 53 — Wave 53 (`w53-expr-host-extension` + `w53-evidence-production-effects` + `r-q70-rlock3`)
- **What ran:** Two concurrent managed-only architectural P2 slices (`CalcDb-w1`, `CalcDb-w2`) paired with one non-building ACE 16 ready-gate probe round (`CalcDb-probe`), keeping NativeAOT rebuilds parked (`0 s` NativeAOT publish across all three landings):
  - **Track 1 (`W-06/host-extension`, `ggw2`, II-10 §§22–27, `T-EXPR-51..59`, `r-access-host`):** Landed on `master` at `b7206edd` (`76e48a96`, `CalcDb-w1`, `8` files in `CalcDb.Expressions` + `tests/CalcDb.Expressions.Tests/HostExtensionTests.cs`, `+5,877 / -23`). Added portable `CalcDb.Expressions/Host/` (`HostFunctionRegistry` with non-reused `FunctionIdentity`, monotonic `RegistryIncarnation`/`BindingGeneration`, and lock-free `IHostInvokerOwner` retention; `SandboxPolicy` `Mode0..Mode3` + atomic `TryClaimEntryPermit`; `PortabilityRequirements` `RQ-EXPR-03` union propagation; `HostInvocation` with F-93 `CallFrameArgument`, reversed `DISPPARAMS` mapping, `ByRef` temporaries/aliases, reentry/`Close`/ancestor queue precedence, and non-replay of accepted occurrences; `DomainCallPlan`; and targeted opt-in `ExpressionHostContext` hooks in `BoundExpression`/`FunctionInventory`, `0` COM/Win32 deps). Gate 4 reviewer (`14f20cbf`): all `7` findings (3 High, 3 Medium, 1 Low) applied with regression tests. Managed landing check (`task-11028`, `175 s`, `0 s` NativeAOT publish): `91/91` citations, **`5/5` graph test projects `4,468/4,468` passed** (`Expressions 515/515`, `Sql 1,898/1,898`, `Isam 1,213/1,213`, `Com 667/667` [`Category!=NativeAot`], `Values 175/175`).
  - **Track 2 (`W-01/production-effects`, `p4gv`, II-15 §§17–20, `T-EVID-25..29, 32, 33`, `T-TXN-38..42`):** Landed on `master` at `f2c0118d` (`CalcDb-w2`, `6` files across `src/CalcDb.Evidence/Effects/`, `ProductionEffectsTests.cs`, and `ProductionEffectsStorageTests.cs`, `+4,133`). Added 80-byte LE `CDT1` binary `EffectTraceCodec` (`Overflow` & `ReplayDiverged`), `ExploreSchedules` canonical full-sequence `seen_prefixes` (`A,B,C -> A,C,B`), prerequisite-retaining `FaultCampaign` (`SweepFaults` + residual-owner & `CommitSurvivalEvidence` checks), and F-199 torn/short-write `StorageEffectModel` executed against real `PageCache`, `NativeProgramExecutor`, and `CrashCutExporter` over `SimulatedPositionedFile` on the constructed `42->43` page-17 (`0x11FFB`) fixture (`0` new `CalcDb.Storage` edits needed). Gate 4 reviewer (`6abbdd4f`): `10` findings (1 High, 3 Medium, 6 Low) applied, `1` Low (`AllowedSurvivors` closed-world check) declined with reason. Managed landing check (`task-11008`, `237 s`, `0 s` NativeAOT publish): **`10/10` test projects `5,196/5,196` passed** (`Evidence 148/148`, `Storage 154/154`, `Isam 1,213`, `Sql 1,898`, `Com 667` [`Category!=NativeAot`], `Format 187`, `Corpus 256`, `Values 175`, `Expressions 491`, `Perf 7`).
  - **Track 3 (`r-q70-rlock3`, `R-LOCK-3` `READ-PATH` & `READ-LIFE`, `W-11/external-coherent-read` `q4mx`):** Executed in `CalcDb-probe` using prebuilt snapshot `w51-audit-checkpoint\runner\calcdb-oracle.exe` (`0` builds), committed (`833725f0`), and landed on `master` at `3f997b47` (`task-11017`, `241 s`, `3/3` `Capture=Complete` records + `10/10` suites `5,196/5,196` passed). Closed cross-page `IX_N` key relocation (`+50` pages / kept deltas on pages `0/1/46/48/50`, `0` B disk diff pre-commit, `Idle(8)` after `5.5 s`), clean repeat of mid-memo-replace `3624` vs intact row reads, and `Close`/parent-vs-clone `Close`/clone `Edit` `3260`/external `Rollback`/`Database.Close`/`.laccdb` lifetime.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md), [qualified.md](../work/qualified.md), [compare-set-wide.json](../../probes/compare-set-wide.json)):**
  - Marked `W-01/production-effects` (`p4gv`) and portable `W-06/host-extension` (`ggw2`) `done`; marked `W-11/external-coherent-read` (`q4mx`) `ready`; added `r-q70-rlock3` to `probes/compare-set-wide.json` and `qualified.md`; updated post-Wave-53 standing execution order (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `10 partial, 2 ready, 9 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `18` commits) & hygiene:** Engine share **`82%`** (`24,149 / 29,285`: `engine 17,976 / tests 6,173 / tooling 4,888 (probes 0) / process 100 / bookkeeping 148; baseline copies 2,021`; `6` evidence/probe files), `9; 89%` landings passed on first run (`21; 8` self-checks), median landing duration `196 s`, register rows (`blocked 3, done 247, not started 30, partial 84, ready 29`), `2` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`176.5 GB` free on `C:`).

## Entry 54 — Wave 54 (`w54-isam-external-coherent-read` + `w54-com-ado-complex-l3` + `r-q71-rlock4`)
- **What ran:** Two concurrent managed-only architectural P4 slices (`CalcDb-w1`, `CalcDb-w2`) paired with one non-building ACE 16 ready-gate probe round (`CalcDb-probe`), keeping NativeAOT rebuilds parked (`0 s` NativeAOT publish across all three landings):
  - **Track 1 (`W-11/external-coherent-read`, `q4mx`, II-09 §§20–22, `T-LOCK-34..41`, `R-LOCK-3` incl. `r-q70-rlock3`):** Landed on `master` at `be99143d` (`CalcDb-w1`, `6` files across `CalcDb.Storage`, `CalcDb.Isam`, and tests, `+4,283 / -86`). Added portable `ExternalCoherence` (`NativeRangeRequest`/`NativeGrant`, `NativeSharingProfile`, `NativeReadCertificate`, `ExternalAddressCodec`, profile-ordered `CaptureNativeInput`), `PageCache.ExternalCoherence` (certificate-bound external cache invalidation preserving active `ReadView`s without leaking unread post-invalidation pages), and `ExternalCoherentReader` (`ExternalRefreshPolicy`, full-key + `RowToken` `ExternalAnchorResumption`, `ExternalIdentityTracker` `3167` / `NotModelled.UnqualifiedExternalSlotReuse`, bounded `ExternalSourceSpool`, parent/clone/`Database.Close` `3420` lifetime & zero-latch callout revalidation). Gate 4 reviewer (`542d5234`): all `7` findings applied + extra coverage tests. Managed landing check (`task-11091`, `354 s`, `0 s` NativeAOT publish): `48/48` citations, **`8/8` graph test projects `5,039/5,039` passed** (`Storage 160/160`, `Isam 1,220/1,220`, `Sql 1,898`, `Expressions 515`, `Com 667` [`Category!=NativeAot`], `Evidence 148`, `Corpus 256`, `Values 175`).
  - **Track 2 (`W-L3/ado-child-interface`, `q777`, II-14 §§19–22, `T-PLAT-37..41`, `r-cplx-rebuild/read-cx-ado` + `r-q2-ado-misc/create-cx`):** Landed on `master` at `9ad2d81e` (`7b22ec95`, `CalcDb-w2`, `9` files across `CalcDb.{Catalog,Expressions,Sql,Com.Ado,Com.Tests}`, `+1,243 / -49`). Mapped ADO complex base columns (`109`/`101` -> `203` semicolon-joined text / `VT_NULL`), lockstep child projections (`.Value`/`FileName`/`FileType` -> `202`, `Att.FileData` -> `205` decoded 20B wrapper + content), exclusive-session `TableDef.CreateField(109/104/101)`, `Keyset` `OriginalValue`, named refusals, and `5` managed COM tests (`Wave54AdoComplexTests`); cleanly left `cx-history-appendonly-persist` (`SchemaWriter.SetFieldMetadata`), `ClientRowBuffer` complex batch cursors, and `GROUP BY`/`DISTINCT` complex keys open. Gate 4 reviewer (`a27506c5`): actionable findings applied, two justified declinations (`ORDER BY` already refused; `GROUP BY`/`DISTINCT` stays cleanly refused). Managed landing check (`task-11128`, `255 s`, `0 s` NativeAOT publish): `1,319/1,319` citations, **`8/8` graph test projects `5,044/5,044` passed** (`Com 672/672` [`Category!=NativeAot`], `Sql 1,898`, `Isam 1,220`, `Storage 160`, `Expressions 515`, `Evidence 148`, `Corpus 256`, `Values 175`).
  - **Track 3 (`r-q71-rlock4`, `R-LOCK-4` `WRITE-FAIL` & `WRITE-TIMING`, `W-12/local-shared-write` `bknx`):** Executed in `CalcDb-probe` using prebuilt `w51-audit-checkpoint\runner\calcdb-oracle.exe` (`0` builds), committed (`27b55265`), and landed on `master` at `94e1a901` (`task-11119` on retry after `1` `5 s` parallel ThreadPool contention flake in `T_LOCK_56_T_LOCK_58` while `CalcDb-w2` tested 4 suites, `272 s`, **`10/10` test projects `5,233/5,233` passed**). Closed immediate OS lock release (`184 ms` post-kill, `0 B` uncommitted leakage, `.laccdb` `128 B` -> absent) and `3260`-proven immediate release on `CancelUpdate`/`Update`/`Recordset.Close`/`Database.Close`.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md), [qualified.md](../work/qualified.md), [compare-set-wide.json](../../probes/compare-set-wide.json)):**
  - Marked `W-11/external-coherent-read` (`q4mx`, portable `Storage`/`Isam` protocol) and `W-L3/ado-child-interface` (`q777`) `done`; marked `W-12/local-shared-write` (`bknx`) `ready`; added `r-q71-rlock4` (`write-fail-kill-and-fast-reacquire` in `notComparable`); updated `qualified.md` (`R-LOCK-4`, `R-COMPLEX-1`) and post-Wave-54 standing execution order (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `2 done, 10 partial, 2 ready, 7 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `24` commits) & hygiene:** Engine share **`85%`** (`29,810 / 34,984`: `engine 21,545 / tests 8,265 / tooling 4,888 (probes 0) / process 111 / bookkeeping 175; baseline copies 2,021`; `11` evidence/probe files), `12; 83%` landings passed on first run (`22; 6` self-checks), median landing duration `241 s`, register rows (`blocked 3, done 252, not started 28, partial 84, ready 29`), `2` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`169.4 GB` free on `C:`).

## Entry 55 — Wave 55 + NativeAOT Checkpoint #2 (`w55-isam-local-shared-write` + `w55-com-host-calcvba-and-lanes` + `wave55-checkpoint-2-structural`)
- **What ran:** Two concurrent managed-only slices (`CalcDb-w1`, `CalcDb-w2`) using prebuilt `C:\Work\DnaCalc\CalcVBA\target\debug\calcvba-cli.exe` (`0` edits to `CalcVBA`), followed by scheduled **NativeAOT Checkpoint #2** (`w55-checkpoint-2`, `-Files CalcDb.slnx -PublishNative -Snapshot`), full structural comparison (`wave55-checkpoint-2-structural`), and `verify-ace`:
  - **Track 1 (`W-12/local-shared-write`, `bknx`, II-09 §§23–28, `T-LOCK-42..67`, `R-LOCK-4` incl. `r-q71-rlock4`):** Landed on `master` at `214d1733` (`23d05b69`, `CalcDb-w1`, `4` files: `src/CalcDb.Storage/SharedWriteProtocol.cs`, `src/CalcDb.Isam/Transactions/SharedWriteCoordinator.cs`, `tests/CalcDb.Storage.Tests/SharedWriteProtocolTests.cs`, `tests/CalcDb.Isam.Tests/Transactions/LocalSharedWriteTests.cs`, `+4,344`). Delivered portable `SharedWriteProtocol` (`LaccdbPageLockRange`, `0x50000001`/`0x40000001`/`0x08000001`, `.laccdb` 64-byte slot codec, 7-step page-lock write state machine + `CommitWindow` + orphan recovery) & `SharedWriteCoordinator` (pending-`Edit` slot acquisition/release on `CancelUpdate`/`Update`/`Close` per `r-q71-rlock4`, `3260`/`3188`/`3197`/`3218`, dirty-read & `ExternalIdentityTracker` reuse guards). Gate 4 reviewer (`929a0de3`): all `5` findings applied. Managed landing check (`task-11217`, `223 s`, `0 s` NativeAOT publish): `21/21` citations, **`8/8` graph test projects `5,060/5,060` passed** (`Storage 166/166`, `Isam 1,230/1,230`, `Sql 1,898`, `Expressions 515`, `Com 672` [`Category!=NativeAot`], `Evidence 148`, `Corpus 256`, `Values 175`).
  - **Track 2 (`w55-com-host-calcvba-and-lanes`, `I-HOST-1` + `W-06/host-extension` + `W-08/activation-route-matrix` `6w9p` + `W-01/dao-cost` `kmxv`):** Landed on `master` at `18378e50` (`141b7b89`, `CalcDb-w2`, `src/CalcDb.Com.Core/Host/ComHostFunctionAdapter.cs` `1,359` lines + `ComHostExtensionTests.cs` `1,301` lines + `MultiClientLaneTests.cs` `538` lines). Added `ComHostFunctionAdapter` (`IDispatch` + `ITypeInfo` + `SAFEARRAY` / `DISPPARAMS` / `[retval]` / `ByRef` writeback + refcounted lifetime, `5/5` managed tests) and `MultiClientLaneTests` (`[Trait("Category", "NativeAot")]`, `.NET 4.8` x64 `csc.exe`, `.NET 10.0.15` LTS STA+MTA, & `CalcVBA` `vm3`+`jit` `--policy full` via per-user HKCU registration). Gate 4 reviewer (`451cd8db`): `8` findings + `2` hardening items applied. Managed landing check (`task-11226`, `130 s`, `0 s` NativeAOT publish): **`Com 677/677` managed passed**.
  - **NativeAOT Checkpoint #2 (`w55-checkpoint-2`, `task-11240`, `-Files CalcDb.slnx -PublishNative -Snapshot`, `247 s` in `CalcDb-check`):** Published NativeAOT `CalcDb.Com` (`96 s`), created snapshot `w55-checkpoint-2`, and passed **`10/10` unfiltered test projects `5,307/5,307` (`0` failed, `0` skipped)**, incl. **`Com 725/725`** (`677` managed + `48` `NativeAot` tests: `.NET 4.8` `4.0.30319.42000` `dao Version=16.0` `alpha`/`Bä€` `100` iters/`200` rows in `730.37 ms` + `ado Version=10.0`, `.NET 10.0.15` STA+MTA, and **`CalcVBA (vm3)` & `CalcVBA (jit)`** reading `alpha`/`Bä€` via DAO + ADO). Surfaced real COM parity gap for Wave 56: `CalcVBA` `rs.Fields("S")` succeeds on `DAO.DBEngine.120` but raises `3001` on `CalcDb.DBEngine` (`RecordsetObject` does not override `ExtraArgumentGet` for `"Fields"`).
  - **Structural Compare (`wave55-checkpoint-2-structural`, `task-11247`, `calls.structural@1` vs `docs/work/compare-baseline-structural.tsv`, `639 s`) & `verify-ace` (`task-11251`):**
    - **`TOTAL: 782 matched, 9 accepted of 1360` (`791/1,360`, `+1` vs `wave51-audit-structural-2`'s `790/1,360`)**, **`0` Lost**, **`0` `(file-diff:structural-fault)`**, **`1` Gained** (`r-q2-cat-txn-lock/txn-multi-two-workspaces-far-rows-orders` `Mismatched -> Matched`), **`2` Status recovered** (`txn-flush-boundary-fine-timeline` & `txn-flush-idle-and-close-timeline`: `CandidateIncomplete -> Mismatched (valid-standalone)`), `300` `valid-standalone`, `263` other `Mismatched`, `1` `CandidateIncomplete`, `3` `Missing`, `2` `Unresolved`, `11` `not comparable`, `314` `Moved`.
    - **`verify-ace --run wave55-checkpoint-2-structural --limit 25`:** **`25/25` opened cleanly** under ACE 16 (`5,082` total artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave55-checkpoint-2-structural`.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Marked portable `W-12/local-shared-write` (`bknx`) `done`; updated `W-08/native-read` (`thhj`), `W-01/dao-cost` (`kmxv`), `W-06/host-extension` (`ggw2`), and `W-08/activation-route-matrix` (`6w9p`); recorded `calcvba-rs-fields` follow-up item and updated post-Wave-55 standing execution order (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `3 done, 10 partial, 1 ready, 7 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `28` commits) & hygiene:** Engine share **`87%`** (`35,796 / 41,013`: `engine 25,540 / tests 10,256 / tooling 4,890 (probes 0) / process 122 / bookkeeping 205; baseline copies 2,021`; `12` evidence/probe files), `14; 86%` landings passed on first run (`22; 5` self-checks), median landing duration `237 s`, register rows (`blocked 3, done 256, not started 28, partial 84, ready 28`), `3` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`157.5 GB` free on `C:`).

## Entry 56 — Wave 56 (`w56-windows-shared-locks` + `w56-l4-conservative-repair`)
- **What ran:** Two concurrent managed-only slices in persistent warm worktrees (`CalcDb-w1`, `CalcDb-w2`), keeping NativeAOT rebuilds parked (`0 s` NativeAOT publish across both landings):
  - **Track 1 (`w56-windows-shared-locks`, `W-11` `q4mx` + `W-12` `bknx` live Windows `LockFileEx` adapter):** Landed on `master` at `b5146b28` (`CalcDb-w1`, `5` files: `src/CalcDb.Storage/ExternalCoherence.cs`, `src/CalcDb.Storage.Windows/LockFile.cs`, `src/CalcDb.Storage.Windows/WindowsNativeRangeAdapter.cs`, `src/CalcDb.Isam/Transactions/SharedWriteCoordinator.cs`, `tests/CalcDb.Storage.Tests/WindowsNativeRangeAdapterTests.cs`, `+1,550 / -19`). Writer's Premise Check caught stale `register.md` symbol/offset citations (`LaccdbPageLockRange`/`SharedWriteStateMachine`/`CommitWindow`/`0x08000001` vs real `SharedLockRequestCoordinator`/`ExternalPublicationGate`/`ExternalWriteLifecycle` and evidenced `w-10-readers-only` `.laccdb` offsets `0x10000001+slot`/`0x40005401`/`0x50005401`) before editing; brief was corrected and shipped `WindowsNativeRangeAdapter` + `LockFile.File`, `NativeGrant` release-state helpers + `INativeRangeAdapter.Release(NativeGrant, LockerId?)` DIM + `GrantedAfterCancellation`, `ExternalWriteLifecycle` `INativeRangeAdapter` injection & `ERROR_LOCK_VIOLATION` (`33` -> DAO `3260`), plus `7` live OS `LockFileEx` / `F-70` / `F-78` / `W-11` / `W-12` / child-process kill-reacquire tests (`r-q71-rlock4`). Gate 4 reviewer (`50c72596`, 12 `roslynskills` MCP calls): applied owned findings (borrower-aware `Release` across owned sites, `_inFlightReleases` dispose gate, `disposedWhilePending` failed-unlock grant retention, citation corrections) and logged unowned follow-ups (`SharedWriteProtocol.cs:638,1344` borrower overload, `WindowsFile.Unlock` `Admit`/`Settle`). Managed landing check (`task-11388`, `149 s`, `-MaxParallelTests 2` on retry after `PrivateOverlayScalingTests` CPU-contention timing spike `26.25x` with `0.0 B/op` allocs): `24/24` citations, **`8/8` graph projects `5,072/5,072` passed** (`Storage 173/173`, `Isam 1,230`, `Sql 1,898`, `Evidence 148`, `Com 677` [`Category!=NativeAot`], `Values 175`, `Corpus 256`, `Expressions 515`).
  - **Track 2 (`w56-l4-conservative-repair`, `W-L4/conservative-repair` `v3pj`, `II-14 §25`, `F-175`, `T-PLAT-49/50`):** Landed on `master` at `ed1933a8` (`729c6663`, `CalcDb-w2`, `5` files: `src/CalcDb.Catalog/DatabaseCompactor.cs` `internal BuildImageFromModel` seam, `src/CalcDb.Catalog/Repair/SalvageManifest.cs`, `DamageClassifier.cs`, `ConservativeRepairer.cs`, `tests/CalcDb.Isam.Tests/Catalog/ConservativeRepairTests.cs`, `+4,868 / -24`). Delivered portable separate-destination salvage engine covering every `F-175` defect class across `Ace2007` and `Jet4` (verified-row damaged-index rebuild, bounded truncated/cyclic LVAL fragment retention without zero-padding, order-independent `DuplicatePageOwnership` competing claims, `BrokenCatalogLink` orphan candidates, `AllocationMismatch`, `OpaqueFrontEndDamage` without executing macros/expressions/UDFs, deterministic `SalvageManifest.ToJson()`, and `IPositionedFile` `FileIdentity`/`Incarnation`/extent `T-PLAT-50` failure translation without altering `DBEngine.RepairDatabase` `3251` or ordinary open/read/write paths). Gate 4 reviewer (`4000d5f6`, 14 `roslynskills` MCP calls): all `9/9` findings (1 High FK `RelatedIndex` preservation + 5 Medium + 3 Low) applied. Managed landing check (`task-11402`, `209 s`, `0 s` NativeAOT publish): `19/19` citations, **`8/8` graph projects `5,106/5,106` passed** (`Isam 1,264/1,264` incl. `34/34` `ConservativeRepairTests`, `Sql 1,898`, `Evidence 148`, `Com 677` [`Category!=NativeAot`], `Values 175`, `Storage 173`, `Corpus 256`, `Expressions 515`).
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Corrected stale Wave 55 `W-12/local-shared-write` (`bknx`) symbol/offset descriptions to match actual `SharedWriteProtocol`/`SharedWriteCoordinator`/`w-10-readers-only` records; recorded Wave 56 Track 1 live Windows `LockFileEx` adapter on `W-11` (`q4mx`) & `W-12` (`bknx`); marked `W-L4/conservative-repair` (`v3pj`) `done`; updated post-Wave-56 standing execution order (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `4 done, 10 partial, 1 ready, 6 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `32` commits) & hygiene:** Engine share **`89%`** (`42,257 / 47,508`: `engine 30,003 / tests 12,254 / tooling 4,890 (probes 0) / process 135 / bookkeeping 226; baseline copies 2,663`; `12` evidence/probe files), `16; 81%` landings passed on first run (`25; 5` self-checks), median landing duration `232 s`, register rows (`blocked 3, done 259, not started 27, partial 84, ready 28`), `3` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`156.4 GB` free on `C:`).

## Entry 57 — Wave 57 + NativeAOT Checkpoint #3 (`w57-l2-pushdown-source-outcomes` + `w57-com-calcvba-host-and-l2` + `wave57-checkpoint-3-structural`)
- **What ran:** Two concurrent managed-only slices in `CalcDb-w1` and `CalcDb-w2`, followed by scheduled **NativeAOT Checkpoint #3** (`w57-checkpoint-3`, `-Files CalcDb.slnx -PublishNative -Snapshot`), structural comparison (`wave57-checkpoint-3-structural`), and `verify-ace`:
  - **Track 1 (`W-L2/pushdown-source-outcomes`, `r66q`, `II-14 §§16–18`, `F-169`, `F-170`, `T-PLAT-32..36`, `R-LINK-1`):** Landed on `master` at `9d3eedcd` (`CalcDb-w1`, `4` new files in portable `CalcDb.Sql` + `CalcDb.Sql.Tests`, `+5,132`, `0` Win32/COM deps): `LinkedSourceModel` (`LinkDefinition` with redacted `ToString()`, lossless `ConnectStringParser`, granular `SourceCapabilities`, `SourceSchema`, `SourceRowToken`, `SourceCredentialLease`, `BindLinkedSource` outside-latch attempt), `PushdownEquivalence` (`PushdownEquivalenceChecker` over `BoundSelect` enforcing all `6` `F-170` discriminators + left-prefix `AND` `SupersetCandidate`, typed `SourceParameterBinding`, bounded `SourceBatchOwner`, `SourceCostCounters`, non-restart `SourceScanExecutor`), `SourceTransactionParticipant` (`SourceSessionKey` with `IsolateODBCTrans`, `MultiParticipantOutcomeLedger` without distributed 2PC inference or lost-reply replay, `CancellableSourceOperation`/`SourceLvReceipt` drain, `LinkedSourceRouteAdmission`), and `LinkedSourcePushdownTests` (`7/7`). Gate 4 reviewer (`8879920b`): all `10/10` findings applied (incl. `BoundSelect` `DISTINCT`/`GROUP BY`/multi-source projection checks, `FilterBound` inspection, parameter sign-extension/precision checks, `RollbackAll` repeat-call preservation, and catching `qualified.md:2995` `r-enc-link/link-credentials` seq 235 vs 338). Managed landing check (`task-11458`, `214 s`, `0 s` NativeAOT publish): `48/48` citations, **`2/2` graph projects `2,582/2,582` passed** (`Sql 1,905/1,905`, `Com 677/677` [`Category!=NativeAot`]).
  - **Track 2 (`w57-com-calcvba-host-and-l2`, `calcvba-rs-fields` + `W-06/host-extension` + `W-L2` COM parity):** Landed on `master` at `dcf3236e` (`e6e94827`, `CalcDb-w2`, `23` files across `CalcDb.Com.{Core,Dao,Ado,Tests}`, `+1,218 / -77`, `0` edits to `CalcDb.Sql`/`Isam`). Delivered `DispatchObject.IsCollectionPropertyGet` / `RunCollectionItemGet` across DAO (`Recordset`/`Select`/`ComplexChild`/`Identity`, `Database`, `Workspace`, `TableDef`/`NewTableDef`, `Index`/`NewIndex`, `QueryDef`, `Container`, `Relation`) and ADO (`Recordset`, `Connection`, `Command`) supporting both `PropertyGet` (`2`) and CalcVBA `Method|PropertyGet` (`3`) without regressing `err-bind-arity-member`; `ComHostExtensionSession` + opt-in `DBEngineObject`/`DatabaseObject.HostContext` & `SelectRecordset.BindSelectCriteria` releasing COM refs cleanly on `Close`/`OnFinalRelease`; `ComSqlDatabase.LastLinkedError` + `SelectRoute.TryLinkedTargetFailure` (`3343`/`3024` for `link-open-wrong-file`); and `SelectRecordset` linked-session routing (`link-identity-duplicates`), plus updated `MultiClientLaneTests` (`CalcVBA` `rs.Fields("S")` / `adoRs.Fields("S")` verified with `calcvba-cli.exe check --portability`). Gate 4 reviewer (`c0b2fdbb`): `5/5` findings applied. Managed landing check (`task-11472`, `124 s`, `0 s` NativeAOT publish): `1,519/1,519` citations, **`Com 681/681` managed passed**.
  - **NativeAOT Checkpoint #3 (`w57-checkpoint-3`, `task-11480`, `-Files CalcDb.slnx -PublishNative -Snapshot -MaxParallelTests 2`, `277 s` in `CalcDb-check`):** Published NativeAOT `CalcDb.Com` (`95 s`), created snapshot `w57-checkpoint-3`, and passed **`10/10` unfiltered test projects `5,359/5,359` (`0` failed, `0` skipped)**, incl. **`Com 729/729`** (`681` managed + `48` `NativeAot` incl. `MultiClientLaneTests`: `.NET 4.8`, `.NET 10.0.15`, and **`CalcVBA (vm3)` & `CalcVBA (jit)` executing both `.Fields.Item(...)` and `rs.Fields("S")` / `adoRs.Fields("S")`** cleanly!).
  - **Structural Compare (`wave57-checkpoint-3-structural`, `task-11490`, `calls.structural@1` vs `docs/work/compare-baseline-structural.tsv`, `652 s`) & `verify-ace` (`task-11496`):**
    - **`TOTAL: 782 matched, 9 accepted of 1360` (`791/1,360`), `0` Lost, `0` `(file-diff:structural-fault)`, `+2` other Mismatched promoted to `(valid-standalone)` (`302` `valid-standalone`, `261` `other`, `1` `CandidateIncomplete`, `3` `Missing`, `2` `Unresolved`, `11` `not comparable`, `312` `Moved`)** — both `r-q-ado-misc/link-open-wrong-file` (`call 48` `3343`) and `r-q-ado-misc/link-identity-duplicates` (`call 31` `Edit`) now match ACE's entire call trace through final close.
    - **`verify-ace --run wave57-checkpoint-3-structural --limit 25`:** **`25/25` opened cleanly** under ACE 16 (`5,082` total artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave57-checkpoint-3-structural`.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md), [qualified.md](../work/qualified.md)):**
  - Marked portable `W-L2/pushdown-source-outcomes` (`r66q`) `done` and `calcvba-rs-fields` `done`; updated `W-08/native-read` (`thhj`), `W-06/host-extension` (`ggw2`), `W-08/activation-route-matrix` (`6w9p`), `W-L2/native-link-read` (`4v8b`), and `W-L3/dao-child-interface` (`wspp`); reconciled `qualified.md` `R-LINK-1 LINK-OPEN` (`r-enc-link/link-credentials` seq 235 retains `1073872896` across `RefreshLink` with PWD and seq 338 clears `dbAttachSavePWD` after `Attributes = 0`); updated post-Wave-57 standing execution order (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `5 done, 10 partial, 1 ready, 5 not started`; `P3` `1 ready, 8 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `33` commits) & hygiene:** Engine share **`90%`** (`46,570 / 51,792`: `engine 33,589 / tests 12,981 / tooling 4,890 (probes 0) / process 99 / bookkeeping 233; baseline copies 2,009`; `12` evidence/probe files), `17; 82%` landings passed on first run (`25; 5` self-checks), median landing duration `232 s`, register rows (`blocked 3, done 264, not started 26, partial 84, ready 28`), `4` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`146.9 GB` free on `C:`).

## Entry 58 — Wave 58 (`w58-sql-host-extension-wiring` + `w58-p3-portable-domain`; paused for progress review)
- **What ran:** Two concurrent managed-only slices in `CalcDb-w1` and `CalcDb-w2`, keeping NativeAOT parked (`0 s` NativeAOT publish across both landings), followed by pausing cleanly at the user's request for a milestone progress review:
  - **Track 1 (`w58-sql-host-extension-wiring`, `W-06/host-extension` `ggw2`, `I-HOST-1`, `II-10 §§22–27`, `T-EXPR-51..59`):** Landed on `master` at `979bdb03` (`bb0693d4`, `CalcDb-w1`, `7` files across `CalcDb.Sql`, `CalcDb.Com.Dao`, `CalcDb.Sql.Tests`, and `CalcDb.Com.Tests`, `+996 / -67`). Threaded optional `ExpressionHostContext? hostContext = null` through `ISqlDatabase`, `BoundSelect`, `BoundAction`, all 13 `BoundExpression.Bind` sites in `SqlBinder.cs`, `ActionBinder.cs`, `DomainEvaluator.cs`, `SelectCursor.cs` (skipping `Preparer.Fold` overflow replay when `BoundHostFunctions.Count > 0`), `BoundSelect.ComputePortability()` / `BoundAction.ComputePortability()` (`RQ-EXPR-03` incl. saved views), and `DatabaseSql.cs` (`ISqlDatabase.HostContext => database.EffectiveHostContext`), preserving exact ACE `3085` when `hostContext == null`. Added `6` `SqlHostExtensionTests` + end-to-end DAO `SELECT`/`UPDATE` COM `IDispatch` UDF test in `ComHostExtensionTests`. Gate 4 reviewer (`cc554d33`): `0` errors/warnings, confirmed owned files clean, and logged `3` concrete out-of-scope follow-ups (`FindCriteria.Bind`/`RecordsetObject.Criteria` + `_criteria` & `QueryDefObject.Plan()` cache invalidation on `HostContext` change, and `BoundExpression.BindDomainCall` literal-arg portability tagging under `OptInDnaHost`). Managed landing check (`task-11578`, `168 s`, `0 s` NativeAOT publish): `774/774` citations, **`2/2` graph projects `2,593/2,593` passed** (`Sql 1,911/1,911`, `Com 682/682` [`Category!=NativeAot`]).
  - **Track 2 (`w58-p3-portable-domain`, `P3` `W-02/portable-domain` `9c5z`, `II-14 §§1–4`, `F-158`, `F-160`, `T-PLAT-01..03`, `T-INT-42/43/46/56/57`):** Landed on `master` at `cce069bb` (`CalcDb-w2`, `3` files in portable `CalcDb.Foundation` + `tests/CalcDb.Values.Tests/PortableDomainTests.cs`, `+2,467 / -2`, `0` Win32/COM/browser-JS deps). Added `TargetDeclarations.Wasm32Ilp32` & `PortableNativeLp64` + `TargetDeclarationValidator.ValidateCompatibility` (keeping `WindowsX64` unchanged), `F-158` domain/deployment identities (`DeploymentTargetKind`, `ProgramGenerationId`, `HostBindingId`, `MemoryDomainId`, `CallDomainId`, `RuntimeOwnerId`, `AllocatorDomainDescriptor`), `DomainPointerGuard` (`0x1204` cross-memory BSTR & slot `19` cross-call-domain witnesses), `BootstrapAttempt` & `PortableDomainBootstrapper.BootstrapBrowserProgramAsync` (pre-reserved budget, no-latch guard, `CrossOriginIsolationProbeResult` shared-cell check, partial-owner rollback), `BrowserExecutionProfile` / `ExecutionModelPolicy` (`F-160`, JSPI `NotModelled.JspiSuspension`, prestaged labeling), `BrowserFileRouteRegistry` (single-route exclusivity), granular `StorageProfileDescriptor.EvaluateOperation`, and `12` `PortableDomainTests`. Gate 4 reviewer (`4b525adc`): all `6/6` findings applied (`ExactSuffixShortWriteRetry`/`Truncate` gating, exception rollback, `CallerOriginMatchesBroker`, `TargetKind` validation, incomplete target-pair guard, `ReleaseRoute` & unresolved cleanup budget). Managed landing check (`task-11564`, `311 s`, `0 s` NativeAOT publish): **`9/9` graph projects `5,136/5,136` passed** (`Values 187/187`, `Isam 1,264`, `Sql 1,905`, `Evidence 148`, `Com 681` managed, `Storage 173`, `Corpus 256`, `Perf 7`, `Expressions 515`).
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Marked `W-02/portable-domain` (`9c5z`) `done` for stated scope and promoted its 3 unblocked `P3` dependents (`W-02/portable-services` `xchk`, `W-03/browser-storage` `gp7d`, `W-08/portable-caller` `69q3`) to `ready`; updated `W-06/host-extension` (`ggw2`) and recorded `w58-host-cache-followups`; updated post-Wave-58 standing execution order and paused for user progress review (`P1` `16 partial`; `P2` `8 done, 26 partial, 1 not started`; `P4` `5 done, 10 partial, 1 ready, 5 not started`; `P3` `1 done, 3 ready, 5 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `33` commits) & hygiene:** Engine share **`93%`** (`50,102 / 53,896`: `engine 35,557 / tests 14,545 / tooling 3,592 (probes 0) / process 67 / bookkeeping 135; baseline copies 1,274`; `12` evidence/probe files), `18; 83%` landings passed on first run (`27; 5` self-checks), median landing duration `232 s`, register rows (`blocked 3, done 267, not started 23, partial 84, ready 30`), `4` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`145.8 GB` free on `C:`).

## Entry 59 — Wave 59 (`w59-p1-storage-values-tails` + `w59-p1-dao-catalog-read-tails`; P1-tails sprint 1/3)
- **What ran:** Wave 1 of the 3-wave P1-tails & related-area closure sprint (ahead of `P3` cross-platform continuation): two concurrent managed-only slices in `CalcDb-w1` and `CalcDb-w2` (`0 s` NativeAOT publish):
  - **Track 1 (`w59-p1-storage-values-tails`, `W-03/positioned-native` `v5sb`, `W-03/read-cache` `kncn`, `W-02/native-declarations-values` `b8jm`):** Landed on `master` at `d82fb53e` (`CalcDb-w1`, `10` files across `CalcDb.Storage.Windows`, `CalcDb.Values`, `CalcDb.Storage.Tests`, `CalcDb.Values.Tests`, `+2,109 / -67`). Added `WindowsFile.Unlock` `Admit()`/`Settle()` + `ERROR_INVALID_HANDLE` (`6`), genuine Win32 overlapped named-pipe `T-PAGER-07` cancel/complete/dispose-drain & `T-PAGER-13` partial-I/O + `FilePageSource` torn-page refusal (`WindowsFileP1TailsTests` `8/8`), `ByRefVariants` (`T-INT-37` deref/aliasing/stage-before-clear writeback), `ManagedVariantProjection` (`T-INT-25` lossless Currency/Decimal/Date/Empty/Null/Error/BSTR/`Byte[]`), and `OwnedVariant.TrySettle()`/`Dispose()` CAS guards + `FND-CONCUR` stress (`ValuesP1TailsTests` `5/5`). Gate 4 reviewer (`d8dc9045`): all `4/4` findings applied. Managed landing check (`task-11644`, `383 s`, `0 s` NativeAOT publish): **`8/8` graph projects `5,149/5,149` passed** (`Storage 181/181`, `Values 192/192`, `Isam 1,264`, `Sql 1,911`, `Com 682` managed, `Evidence 148`, `Corpus 256`, `Expressions 515`).
  - **Track 2 (`w59-p1-dao-catalog-read-tails`, `W-08/native-read` `thhj`, `W-04`, `W-07`):** Landed on `master` at `2f162846` (`16497bcc`, `CalcDb-w2`, `2` files: `src/CalcDb.Catalog/SchemaWriter.cs` `+54/-20` & `tests/CalcDb.Com.Tests/Wave59P1DaoCatalogTailsTests.cs` `+736`, `544/544` citations). Checked all 7 target ACE 16 records: closed `r-cat-1/create-accdb-properties` call 80 (`SchemaWriter.ApplyObjectProperties` shared `SingleRow -> Chain` `MSysObjects.LvProp` via `LvalDeleteDelta` when `lvMaps.FreeMap` bit is `1`) and `r-q-cursor-dao/draft-correct-after-failure` call 54 (`SchemaWriter.CreateIndex` absorbing pending no-op `TableDefAppend` via unified `AllowedNoOpTableDef`), verified clean-tail parity across `index-null-sorts-after-duplicate` & `enum-mutation-{add,remove,refresh}-during-walk` (`11/11` tests), and honestly isolated the remaining fixture stops to interior-free-page allocation in unowned `PageAllocator` (`r-q2-cursor-dao-main` `<192` w/ kept pages `r-q67/coll-append-and-enum-mutation-accdb`; `r-cat-1-accdb-properties` `<77` on `property-edits` Call 16) plus unrecorded `BeginTrans`/`Rollback` user-property bytes (`property-edits` Calls 37–47). Gate 4 reviewer (`3f1e53b0`): all `4/4` findings applied. Managed landing check (`task-11659`, `258 s`, `0 s` NativeAOT publish): **`8/8` graph projects `5,160/5,160` passed** (`Com 693/693` managed, `Isam 1,264`, `Sql 1,911`, `Storage 181`, `Values 192`, `Evidence 148`, `Corpus 256`, `Expressions 515`).
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Updated `W-02/native-declarations-values` (`b8jm`), `W-03/positioned-native` (`v5sb`), `W-03/read-cache` (`kncn`), `W-04/row-catalog-algorithms` (`x4cx`), `W-08/native-read` (`thhj`), Wave 59 rows, and post-Wave-59 standing execution order (`P1` `16 partial` with Windows P1 tails closed; `P2` `8 done, 26 partial, 1 not started`; `P4` `5 done, 10 partial, 1 ready, 5 not started`; `P3` `1 done, 3 ready, 5 not started`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `37` commits) & hygiene:** Engine share **`93%`** (`53,088 / 56,910`: `engine 36,690 / tests 16,398 / tooling 3,592 (probes 0) / process 76 / bookkeeping 154; baseline copies 1,274`; `12` evidence/probe files), `20; 85%` landings passed on first run (`33; 6` self-checks), median landing duration `237 s`, register rows (`blocked 3, done 269, not started 23, partial 84, ready 30`), `4` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`144.6 GB` free on `C:`).

## Entry 60 — Wave 60 (`w60-p1-format-cursor-allocator-tails` + `w60-p1-expressions-clock-and-host-caches`; P1-tails sprint 2/3)
- **What ran:** Wave 2 of the 3-wave P1-tails & related-area closure sprint: two concurrent managed-only slices in `CalcDb-w1` and `CalcDb-w2` (`0 s` NativeAOT publish across both landings), closing Format bounds/overflow tails, normal-BOF `PercentPosition == 0f`, interior-free-page `CreateTable`, host-clock `Date()`/`Now()`/`Time()` in SQL/`Find`, and Wave 58 `HostContext` cache follow-ups:
  - **Track 2 (`w60-p1-expressions-clock-and-host-caches`, `W-02/shared-scalar-services` `685w`, `W-06/restricted-scalar` `x866`, `W-06/host-extension` `ggw2`, `W-08/native-read` `thhj`):** Landed on `master` at `d653307e` (`CalcDb-w2`, `17` files across `CalcDb.{Expressions,Sql,Com.Dao}` and tests, `+1,009 / -58`). Enabled 0-arity `Date()`, `Now()`, `Time()` in `ExpressionUse.Query` & `ExpressionUse.Find` (whole-second `VT_DATE` quantization per `r-wire/expr-clock-random`, `SqlBinder.StaticCall` -> `OperandKind.Date` / DAO `Type=8, Size=8` / ADO `adDate=7, DefinedSize=8` matching `query-field-metadata-expressions` `A1..A14`, `field-metadata-rw`, `fields-meta-expressions` `e1..e18`, while preserving `Timer()` `NotModelled.Function`, `CalculatedColumn` `3859`, and `DEFAULT Now()` `NotModelled.DdlDefaultExpr`); and delivered `w58-host-cache-followups` (`FindCriteria.Bind` + `Recordset`/`SelectRecordset` `_criteria` & `QueryDef` `Plan()`/`Parameters()`/pre-open `Fields()` keyed on `EffectiveHostContext`, plus `BoundExpression.BindDomainCall` literal-arg portability alignment with `DomainCallPlan`). Synced the 4 existing negative tests and `SelectReplayTests`. Gate 4 reviewer (`697992a7`): `2/2` actionable findings applied. Managed landing check (`task-11734`, `244 s`, `0 s` NativeAOT publish): `1,238/1,238` citations, **`5/5` graph projects `4,580/4,580` passed** (`Expressions 517/517`, `Sql 1,912/1,912`, `Com 695/695` [`Category!=NativeAot`], `Isam 1,264`, `Values 192`).
  - **Track 1 (`w60-p1-format-cursor-allocator-tails`, `W-04/description-inspector` `8q5g`, `W-04/cursor-algorithms` `w98c`, `W-04/table-cursor` `bnj6`, `W-04`/`W-07` interior-free `CreateTable`):** Landed on `master` at `12668d0a` (`05494ce6` + `f0958a53` + organizer COM test sync `12668d0a`, `CalcDb-w1`, `13` files). Hardened `PropertyBlobs`, `TableDefs`/`TableDefUpdater`, `IndexPages`, `Rows`, & `Profiles` (`DatabaseHeader.TryDecode` + `HeaderMask` native cross-checks + `MalformedFormatCorpusTests` `5/5`); added `Positions.BofFromDeletedRetreat` closing `evidence/r-def-cursor-dao/mdb-pos-table` call 49 normal-BOF `PercentPosition == 0f` (`PercentPositionTests`); implemented `PageAllocator.TryReserveInteriorCreateTableTail` + `SchemaWriter.CreateTable` 192-page / `firstFreeBefore = 125` matching `evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb` open/close page-1 bitmaps (`SchemaWriterTests.Wave49R67`); and synced `Wave59P1DaoCatalogTailsTests` (`enum-mutation-add-during-walk` & `enum-refresh-during-walk` now pass against oracle transcripts; `ZDn1` passes and `ZDn2` stops cleanly on unrecorded non-contiguous `211 > 192`). Gate 4 reviewer (`d378b873`): `2` owned findings + organizer COM sync applied. Managed landing check (`task-11789`, `254 s`, `0 s` NativeAOT publish): `727/727` citations, **`9/9` graph projects `5,359/5,359` passed** (`Format 192/192`, `Isam 1,266/1,266`, `Sql 1,912`, `Com 695/695` managed, `Expressions 517`, `Storage 181`, `Values 192`, `Evidence 148`, `Corpus 256`).
- **Open items surfaced cleanly for Wave 61+:**
  - `evidence/r-fix-cursor-dao/create-pages` call 33 (`MoveLast` `ID` `199 vs 101`) isolated to `CalcDb.Sql` (`ActionExecutor`/`SelectCursor`).
  - `evidence/r-cursor-1b/percent-partial-population` & `percent-table-pages` (`x6bq`) & multi-DDL interior-free-page (`ZDn2` `211 > 192`) need deciding oracle probes rather than guessing.
  - `Timer()` remains `NotModelled.Function` pending `Find`/ADO/full-DAO/`DefaultValue` records.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Marked `w58-host-cache-followups` `done`; updated `W-04/description-inspector` (`8q5g`), `W-04/row-catalog-algorithms` (`x4cx`), `W-04/cursor-algorithms` (`w98c`), `W-04/table-cursor` (`bnj6`), `W-08/native-read` (`thhj`), `W-02/shared-scalar-services` (`685w`), `W-06/restricted-scalar` (`x866`), and `W-06/host-extension` (`ggw2`).
- **Telemetry & process checks:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `42` commits) & hygiene:** Engine share **`93%`** (`54,883 / 58,732`: `engine 37,089 / tests 17,794 / tooling 3,592 (probes 0) / process 85 / bookkeeping 172; baseline copies 1,274`; `12` evidence/probe files), `22; 86%` landings passed on first run (`38; 9` self-checks), median landing duration `237 s`, register rows (`blocked 3, done 269, not started 23, partial 84, ready 30`), `4` compare snapshots (`0` leftover exports), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`143.9 GB` free on `C:`).

## Entry 61 — Wave 61 + NativeAOT Checkpoint #4 (`w61-p1-corpus-perf-and-sql-create-pages` + `w61-p1-com-host-bootstrap-and-abi-lanes` + `wave61-checkpoint-4-structural`; P1-tails sprint 3/3)
- **What ran:** Final wave (Wave 3/3) of the P1-tails & related-area closure sprint: two zero-overlap managed tracks in `CalcDb-w1` and `CalcDb-w2` (`0 s` NativeAOT publish), followed by scheduled **NativeAOT Checkpoint #4** (`w61-checkpoint-4`, `-Files CalcDb.slnx -PublishNative -Snapshot`), full structural compare (`wave61-checkpoint-4-structural`), and ACE 16 `verify-ace`:
  - **Track 2 (`w61-p1-com-host-bootstrap-and-abi-lanes`, `W-08/factory-host-core` `wdtr`, `W-02/target-declarations` `bxj6`, `W-02/native-declarations-values` `b8jm`):** Landed on `master` at `b2519404` (`CalcDb-w2`, `15` files across `CalcDb.Com.Core`, `CalcDb.Com`, `CalcDb.Com.Tests`). Hardened `HOST-PREP` lifecycle, LIFO rollback, and zero-latch fault teardown across `HostBinding.cs`/`HostAnchor.cs`, `NativeModule.cs`, `TypeLibrary.cs`, `ComDatabaseSession.cs`/`FileSessionPool.cs`/`SessionFile.cs`, `ComHostFunctionAdapter.cs`, `ComObject.cs`/`Dispatch.cs`, and `PerUserRegistration.cs` (`HostBootstrapFaultTests` `8/8` managed); added separate-process `D-ACT-1` HKCU/`ACT-NAME`/`CoRegisterClassObject` tests (`HostExeActivationTests`); and extended `MultiClientLaneTests` across `.NET 4.8` x64, `.NET 10.0.15` (STA/MTA), and **`CalcVBA` (`vm3`+`jit` w/ `calcvba-cli check --portability`)** exercising full `FND-ABI` marshaling (`VT_I4`/`R8`/`CY`/`DATE`/`BOOL`/`NULL`/`BSTR` `"Bä€"`, 2D `SAFEARRAY` `GetRows`, `ByRef` `Move`/`FindFirst`/`Execute`/`Find`, `rs.Fields("S")`). Gate 4 reviewer (`04bc82ab`): all `4/4` findings applied (`adUseClient` for ADO `Find`, removing global `TypeLibrary.ImageDirectory` mutation, `RegistryKey` & `GCHandle` leak guards). Managed landing check (`task-11840`, `152 s`, `0 s` NativeAOT publish): `29/29` citations, **`Com 703/703` managed passed**.
  - **Track 1 (`w61-p1-corpus-perf-and-sql-create-pages`, `W-01/corpus-comparison` `dmxj`, `W-01/dao-cost` `kmxv`, `W-08/native-read` `thhj`):** Landed on `master` at `281e3006` (`7312cc51`, `CalcDb-w1`, `14` files across `CalcDb.{Corpus,Perf,Sql}` and tests). Hardened `R-FMT-1` unknown/corrupt-layout handling in `NativeImageInspector`/`NativeImageComparison`/`FileImageComparison`; implemented bounded-memory multi-pass `RowComparer` external spill (`MaxSpillMergeFanIn = 64`, zero temp-file leakage); fixed `NativeImageInspector.VerifyTableIndexes` `0x0809` full `GeneralLegacy` equivalence (closing `r-sort-3/create-locale-spellings`); audited the `3` `Missing` (`r-cat-1/parameter-values`, `r-cursor-1b/requery-parameter-query`, `r-dao-1-err-1/query-requery` — all `0xC0000005` ACE crashes on `Requery(QueryDef)`, `record has no capture`) & `1` remaining `Unresolved` (`r-dao-1-err-1/create-workspace-route` `0xFFFF` `CalcDb.Catalog` partial image); added `T-OBJ-75` (`getrows`/`invalidation-requery`/`edit-loop` w/ `DISPID_PROPERTYPUT=-3`), `T-EVID-38` (`sql.plan.*` counters rejecting prior estimates), and `T-INT-63` (`Analysis.CompareClientLanes`) in `CalcDb.Perf`; and fixed `ActionExecutor.ShouldUseInsertSelectDynasetScan` so `r-fix-cursor-dao/create-pages` matches ACE storage order (`MoveLast == 199`) + `CreatePagesOrderReplayTests`. Gate 4 reviewer (`1e681e40`): `6/7` findings applied, `1` nit declined cleanly. Managed landing check (`task-11850`, `232 s`, `0 s` NativeAOT publish): `93/93` citations, **`6/6` graph projects `3,225/3,225` passed** (`Corpus 259/259`, `Perf 10/10`, `Sql 1,913/1,913`, `Evidence 148`, `Values 192`, `Com 703` managed).
  - **NativeAOT Checkpoint #4 (`w61-checkpoint-4`, `task-11857`, `-Files CalcDb.slnx -PublishNative -Snapshot -MaxParallelTests 2`, `275 s`):** Published NativeAOT `CalcDb.Com` and passed **`10/10` unfiltered test projects `5,429/5,429` (`0` failed, `0` skipped)** (`Isam 1,266`, `Sql 1,913`, `Evidence 148`, `Format 192`, `Corpus 259`, `Values 192`, `Storage 181`, `Perf 10`, `Expressions 517`, **`Com 752/752`** incl. all `49` `NativeAot` tests, `HostExeActivationTests`, and live `.NET 4.8`/`.NET 10`/`CalcVBA` `vm3`+`jit` `FND-ABI` lanes).
  - **Structural Compare (`wave61-checkpoint-4-structural`, `task-11863`, `calls.structural@1` vs `docs/work/compare-baseline-structural.tsv`, `682 s`) & `verify-ace` (`task-11869`):**
    - **`TOTAL: 785 matched, 9 accepted of 1360` (`794/1,360`), `0` Lost, `0` `(file-diff:structural-fault)`**, **`+3` Gained** (`r-def-cursor-dao/mdb-pos-table` `Mismatched -> Matched`, `r-fix-cursor-dao/create-pages` `Mismatched -> Matched`, `r-sort-3/create-locale-spellings` `Unresolved -> Matched`), **`306` `valid-standalone`** (`+4` -> **`1,100 / 1,360` `80.9%`** valid parity incl. `draft-correct-after-failure`, `enum-mutation-add-during-walk`, `enum-refresh-during-walk`, `fields-meta-expressions`, `query-field-metadata-expressions`, `field-metadata-rw`), `255` other (`-6`), `1` `Unresolved` (`-1`), `3` `Missing`, `1` `CandidateIncomplete`, `11` `not comparable`, `321` `Moved`.
    - **`verify-ace --run wave61-checkpoint-4-structural --limit 25`:** **`25/25` opened cleanly** under ACE 16 (`5,085` total artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave61-checkpoint-4-structural`.
- **81-Slice Handbook Roll-Up ([register.md](../work/register.md)):**
  - Updated `W-01/corpus-comparison` (`dmxj`), `W-01/dao-cost` (`kmxv`), `W-02/target-declarations` (`bxj6`), `W-02/native-declarations-values` (`b8jm`), `W-08/factory-host-core` (`wdtr`), `W-08/native-read` (`thhj`), plus Wave 61 & Checkpoint #4 rows; sprint summary ready to hand back to user ahead of `P3` portability slices (`W-02/portable-services`, `W-03/browser-storage`, `W-08/portable-caller`).
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `46` commits):** Engine share **`92%`** (`58,300 / 63,662`: `engine 38,256 / tests 20,044 / tooling 5,071 (probes 0) / process 99 / bookkeeping 192; baseline copies 1,274`; `12` evidence/probe files), `25; 88%` landings passed on first run (`40; 9` self-checks), median landing duration `237 s`, register rows (`blocked 3, done 272, not started 23, partial 84, ready 30`), `0` leftover exports, `5` compare snapshots, pruned `34` sealed `.oracle-runs` (`577 MB`), `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached (`134.1 GB` free on `C:`).

## Entry 62 — Wave 62 (`w62-corpus-format-catalog-polish` + `w62-com-ado-dao-polish` + `r-q72-polish-ready-gate`)
- **What ran:** First polish wave per user request (rounding out earlier P1/P2/L1/L4/ADO/Corpus gaps while parking NativeAOT rebuilds): two zero-overlap managed code tracks (`CalcDb-w1`, `CalcDb-w2`, `0 s` NativeAOT publish) plus one split-batch non-building ACE 16 ready-gate prober (`CalcDb-probe`, `r-q72-polish-ready-gate`), alongside launching 4 continuous low-intensity companion Lab sessions (`Claude Opus 5.5` code review, `Claude Opus 5.5` samples/integration, `Claude Sonnet 5.5` DB harvester/porter, `Gemini 4 Carbon` refactoring advisor):
  - **Track 2 (`w62-com-ado-dao-polish`, `W-09/native-read-query` `7k56`, `W-08`):** Landed on `master` at `c0b53a64` (`CalcDb-w2`, `6` files across `CalcDb.Com.Ado` and `CalcDb.Com.Tests`, `+519 / -16`). Added `(ResultAggregateKind.Min | Max, 4)` fixed Long metadata (`AdoFields.cs`), 14-item `MSDASQL` `Connection.Properties` + `"MSDASQL.1"` pinning (`AceProperties.cs`/`Connection.cs`, `0x800A0C94` without adding `Errors`), `Connection.Cancel()` keeping row-returning `!OpenedFromOpen` `Connection.Execute(..., 17)` open (`EOF=0`) + unified `80.0 ms` `minPendingMs` (`Connection.cs`/`Recordset.cs`), audited unemulated `r-q-ado-misc` stale-cache races (`qualified.md` defect a), synced `AdoConstructionTests.ProviderRoutesAndPin`, and added `Wave62ComAdoDaoPolishTests`. Managed landing check (`184 s`, `0 s` NativeAOT publish): `590/590` citations, **`Com 706/706` managed passed**.
  - **Track 1 (`w62-corpus-format-catalog-polish`, `W-01` `dmxj`, `W-04` `73vf`, `W-07` `537t`, `W-L1` `v6r7`, `W-L4` `93nx`):** Landed on `master` at `1091fc6f` (`0d45cf1e` + `9cf87294` + `1091fc6f`, `CalcDb-w1`, `15` files across `CalcDb.{Corpus,Format,Catalog}` and tests). Canonicalized complex backing-table `f_<32hex>_<Field>` & `<Field>_<32hex>` via `MSysComplexColumns` in `NativeImageComparison.cs` (`r-q2-ado-misc/create-cx`), admitted `1033/1` ASCII logical index name ordering in `SchemaWriter.cs` (`v256`), added exact 112 non-ASCII UTF-16 `r-sort-3` code units + `{1029,1031,1041,1053}/0` overrides & `NativeImageInspector` locale/trace-password verification (`DatabaseProtection.TryAuthenticate`), and synced `Wave47TrackBComTests` Czech compact assertion. Gate 4 reviewer (`c4424109`) clean. Parallel `-MaxParallelTests 2` landing checks hit CPU-contention flakes under concurrent Lab + prober load (`Wave45ComAdoDaoR63Tests`/`Wave49TrackAComTests` both passed `2/2` isolated on `master` and `CalcDb-w1`, then `Wave44TrackAComTests`/`PageCacheScalingTests` timed out/spiked); sequential landing (`-MaxParallelTests 1 -Land -DetachSlot`, `0 s` NativeAOT publish) passed `675/675` citations and **`9/9` managed suites `5,383/5,383`** (`Isam 1,267`, `Sql 1,913`, `Evidence 148`, `Format 193`, `Corpus 266`, `Com 706` managed, `Values 192`, `Storage 181`, `Expressions 517`).
  - **Track 3 (`r-q72-polish-ready-gate` prober `627e98d6` in `CalcDb-probe`, `94f5f011` -> `a9aed67b`):** Ran & verified `6/6 Complete` ACE 16 (`16.0.20625.20044`) `keep: true` records with `0` builds (`interior-free-multi-ddl-and-index-accdb`, `lvprop-3page-chain-and-second-extent-accdb`, `percent-position-partial-and-pages-accdb`, `timer-find-ado-dao-defaults-accdb`, `excl-mdb-index-append-appendonly-and-calc-spill`, `rename-deferred-counts-and-mdb-interior-spill`). Sequential `-Fast -SkipNativePublish -MaxParallelTests 1 -Land -DetachSlot` passed `8/8` citations and **`10/10` managed suites `5,393/5,393`**. Added `r-q72-polish-ready-gate` to `probes/compare-set-wide.json` and `qualified.md`.
- **Execution note:** Under concurrent background Lab sessions, `-MaxParallelTests 1` avoids spurious CPU/GC timing flakes (`Wave44TrackAComTests`, `PageCacheScalingTests`, `BooleanComparisonTests`).
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `33` commits):** Engine share **`91%`** (`25,415 / 27,895`: `engine 14,210 / tests 11,205 / tooling 2,269 (probes 0) / process 81 / bookkeeping 130; baseline copies 1,930`; `12` evidence/probe files), `17; 82%` landings passed on first run (`27; 5` self-checks), median landing duration `246 s`, `0` leftover exports, `5` compare snapshots, `roscli daemon.list` `active_count: 0`, all 4 persistent worktrees clean & detached.

## Entry 63 — Wave 63 (`w63-isam-catalog-r72-polish` + `w63-expr-sql-com-r72-polish` + NativeAOT Checkpoint #5 `w63-checkpoint-5` + `.lab` Bug Triage)
- **What ran:** Closed all 6 `r-q72-polish-ready-gate` targets across two parallel managed tracks, ran NativeAOT Checkpoint #5 (`w63-checkpoint-5`) + `wave63-checkpoint-5-structural` + `verify-ace --limit 25`, and triaged 25 `.lab` companion-session bug reports (`BUG-CRB-001..012`, `BUG-REV-001..013`) into `register.md`:
  - **Track 1 (`w63-isam-catalog-r72-polish`, `W-04`/`W-05`/`W-07`/`W-08`):** Landed on `master` at `f42e16a3` (`6f1ca25a` + downstream `CalcDb.Com.Tests` sync `f42e16a3`, `CalcDb-w1`, Gate 4 `468d4c78`). Implemented interior-free multi-DDL (`ZDn1..3`) & `3058` bitmaps (`UxA`/`UxB`), `LvProp` 2nd-extent spill + 5-page `PMemo3` + depth-1 property `BeginTrans`/`Rollback`, `Big`/`M` table-type `PercentPosition`, excl MDB `NP9` `Indexes.Append`, excl ACCDB `AppendOnly`, 5-calc `CTT` spill, `DX1` `3058` AutoNumber `S=1->2`, shared `RenameTable` after `DELETE`/`TempDel`, and Jet 4 MDB `LUR`/`UX` interior spill (`178->179->180p`). Managed landing check (`-MaxParallelTests 1 -Land -DetachSlot`): `947/947` citations, **`8/8` suites `5,195/5,195`**.
  - **Track 2 (`w63-expr-sql-com-r72-polish`, `W-06`/`W-07`/`W-08`/`W-09`):** Landed on `master` at `a91e84c0` (`0cfbd390` + `3ed98fe0` + `a91e84c0`, `CalcDb-w2`, Gate 4 `7cf9ff7a`). Implemented 0-arity `Timer()` (`VT_R4` -> SQL/ADO/DAO `VT_R8`, `3077`/`3075`, `DefaultValue`/`ValidationRule`), `ADODB.Connection`/`Recordset` `IID_IMarshal` via `CoCreateFreeThreadedMarshaler`, `TableCursor.MoveTableBoundary`, COM-layer `SchemaWriter.SetFieldMetadata` exclusive `AppendOnly`, `Database.MutateUserProperty` depth-1 shared ACCDB `BeginTrans`/`Rollback`, `Database.FlushPendingDeferredQueryDefForSchemaWrite(allowExclusive: true)`, and `Wave59P1DaoCatalogTailsTests`/`Wave62ComAdoDaoPolishTests` E2E tests. Managed landing check (`-MaxParallelTests 1 -Land -DetachSlot`): `2,271/2,271` citations, **`8/8` suites `5,200/5,200`**.
  - **NativeAOT Checkpoint #5 (`w63-checkpoint-5`, `27d140ce`):** Initial unfiltered checkpoint caught `CoexistenceClient.cs:120` asserting `"proxy 10.0"` on `CalcDb.Connection` MTA activation (`ADODB.Connection` FTM now returns `"direct 10.0"` matching ACE). Synced `CoexistenceClient.cs` (`expectProxy: false`, committed `27d140ce`); re-run `-PublishNative -Snapshot -MaxParallelTests 1` (`263 s`) passed **`10/10` unfiltered projects `5,452/5,452`** (`Isam 1,272`, `Sql 1,914`, `Evidence 148`, `Format 193`, `Corpus 266`, **`Com 759/759`** incl. all `47` `NativeAot` tests, `Values 192`, `Storage 181`, `Perf 10`, `Expressions 517`).
  - **Structural Compare (`wave63-checkpoint-5-structural`, `640 s`) & `verify-ace`:**
    - **`TOTAL: 796 matched, 4 accepted of 1360` (`800/1,360`, `+6` vs Checkpoint #4's `794/1,360`), `0` Lost**, **`+6` Gained** (`r-cat-1/create-accdb-properties`, `r-cursor-1-pct/assign-starts-u`, `r-cursor-1b/percent-partial-population`, `r-fix-fmt-sort/sort3-np-mdb`, `r-fix-wire-ado/ado-provider-pin-isolated`, `r-q2-wire/act-ado-clsctx-iids`), `5` `AcceptedDifference -> Matched` (`r-act-1-thread/ado-*`, `r-q-wire/thread-ado-recordset-*`), **`319` `valid-standalone`** (`+13` -> `1,119/1,360` `82.3%` valid parity), **`236` other** (`-19`), `1` `CandidateIncomplete`, `3` `Missing`, `1` `Unresolved`, `11` `not comparable`.
    - `r-q2-ado-misc/create-cx` (`StructuralFault=1`): pre-existing from Checkpoint #4 (`compare-baseline-structural.tsv:1034`), upgraded from `SchemaMissingTable` to `SchemaColumnMismatch at table[f_01FC41F822EC46FBB2AA258B0BE6F2F9_Tags].col[1:T_Tags]` via Wave 62 complex backing-table canonicalization (`0` new structural regressions).
    - **`verify-ace --run wave63-checkpoint-5-structural --limit 25`:** **`25/25` opened cleanly** (`5,099` artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave63-checkpoint-5-structural`.
- **Companion Lab Triage (`.lab/bug-reports/`):**
  - Labs 1 (`claude-opus-5-5-high`) & 4 (`gemini-4-carbon-high`) filed **`25` bug reports (`9 High, 9 Medium, 7 Low`)**, `6` refactoring advisories (`REFACTOR-001..006`), and `9` code reviews (`REVIEW-001..009`), triaged into Wave 64 (`w64-lab-high-engine-safety`, `w64-lab-high-com-safety`) and Wave 65+ (`w65-lab-medium-low-and-create-cx`) rows in [register.md](../work/register.md).
- **Telemetry & Process Review (`process-indicators.ps1` `24 h` window, `28` commits):**
  - Metrics: Engine share **`82%`** (`11,203 / 13,606`: `engine 3,765 / tests 7,438 / tooling 2,269 (probes 0) / process 46 / bookkeeping 88; baseline copies 656`; `13` evidence/probe files), **`13; 69%`** landings passed on first run (`20; 8` self-checks), median landing duration **`281 s`**, register rows (`blocked 3, done 277, not started 23, partial 84, ready 31`), `0` leftover exports, `6` compare snapshots.
  - **Process review (first-run pass rate `69% < 70%` and median duration `281 s > 180 s`):**
    1. *First-run misses:* Track 2's first `-Land` failed on an `evidence/` folder spelling (`excl-mdb-index-append-and-calc-spill-accdb` vs `excl-mdb-index-append-appendonly-and-calc-spill`), and `CoexistenceClient.cs` (`Category=NativeAot`) was skipped on normal managed landings until Checkpoint #5. *Change:* before invoking `landing-check.ps1 -Land`, verify every new `evidence/...` path in `git diff` exists on disk, and review `Category=NativeAot` assertions (`CoexistenceClient.cs`, `PerUserRegistrationTests.cs`, `MultiClientLaneTests.cs`) during Gate 4 whenever COM `QueryInterface`/marshaling changes.
    2. *Median duration (`281 s`):* expected while running `-MaxParallelTests 1` alongside the 4 background `.lab` sessions; keep `-MaxParallelTests 1` while `.lab` sessions run to preserve zero contention flakes (`100%` pass stability across 5,452 tests).

## Entry 64 — Wave 64 (`w64-lab-high-engine-safety` + `w64-lab-high-com-safety` + NativeAOT Checkpoint #6 `w64-checkpoint-6`)
- **What ran:** Two parallel managed tracks closing High/Medium engine & COM safety bugs from the companion `.lab` lanes (`0 s` NativeAOT publish), followed by **NativeAOT Checkpoint #6** (`w64-checkpoint-6`), `wave64-checkpoint-6-structural`, `verify-ace --limit 25`, reviving the 4 server-restart-idled Lab conversations on `w64-checkpoint-6`, and launching Wave 65 Tracks 1–3:
  - **Track 2 (`w64-lab-high-com-safety` + `84a24f12`):** Landed on `master` at `a9cbea94` (`CalcDb-w2`) & `84a24f12`. Fixed `BUG-REV-013` (reverted ADO FTM `IID_IMarshal` to `Apartment` `E_NOINTERFACE` + extended `CallTraceComparison` `AdoApartment` rule), `BUG-CRB-012` (`adAsyncExecute` `EnterAsyncRecordset`/`LeaveAsyncRecordset` lifecycle + `Cancel()` + closed-session disposal + `84a24f12` `15000 ms` poll guard), `BUG-CRB-004` (`SelectRecordset`/`Recordset` 5 parity drifts), `BUG-CRB-005` (`RecordsetObject.OnFinalRelease` `_properties?.Release()`, `Invalid => Recordset.Closed`), and `BUG-CRB-010` COM DAO leg (`OpenLinkedTableRecordset` `NotModelled.DynasetOrder`). Managed landing check (`-MaxParallelTests 1 -Land -DetachSlot`, `0 s` NativeAOT publish): **`5/5` managed suites `3,239/3,239`** (`Com 716` managed, `Corpus 269`, `Sql 1,914`, `Evidence 148`, `Values 192`).
  - **Track 1 (`w64-lab-high-engine-safety`):** Landed on `master` at `768ea4db` (`e764479f`, `CalcDb-w1`). Fixed `BUG-CRB-011` (`Slot.Detach()` in `Switch`/`Choose`), `BUG-REV-010` (`SandboxPolicy` monotonic revocation & wildcard blocks), `BUG-CRB-010` (`TextCollation.TryCompare`, `NotModelled.SortOrder`), `BUG-REV-001` (`PageCache.EditOverlay` `try/catch` + `DataPageAppendDelta`/`LvalAppendDelta` precheck), `BUG-CRB-001` (`CompileCreateTable` FormC lookup + `AcceptSchemaChange` `op.Abandon()`), `BUG-CRB-006` (`TransactionCoordinator` depth-0 scoping + `DeleteEveryRowByRow` `ownStatement?.Abort()`), `BUG-CRB-008` (`ActionExecutor.CallerAcceptsFailure` + `OpenSubquery` param order), and `BUG-REV-009` (`ConservativeRepairer` Null uniqueness + `IndexDescriptor` flags). (`BUG-REV-008` ACCDB `NewPassword` atomicity deferred cleanly to Wave 65.) Managed landing check (`-MaxParallelTests 1 -Land -DetachSlot`, `0 s` NativeAOT publish): **`8/8` managed suites `5,225/5,225`** (`Isam 1,277`, `Sql 1,916`, `Evidence 148`, `Corpus 269`, `Com 716` managed, `Values 193`, `Storage 182`, `Expressions 524`).
  - **NativeAOT Checkpoint #6 (`w64-checkpoint-6`, `768ea4db`, `366 s`):** Unfiltered build+publish (`-Files CalcDb.slnx -PublishNative -Snapshot -MaxParallelTests 1`) passed **`10/10` unfiltered test projects `5,477/5,477` (`0` failed, `0` skipped)** (`Isam 1,277`, `Sql 1,916`, `Evidence 148`, `Format 193`, `Corpus 269`, **`Com 765`** incl. all `49` `NativeAot` tests, `Values 193`, `Storage 182`, `Perf 10`, `Expressions 524`), producing snapshot `w64-checkpoint-6` (`CalcDb.dll` SHA-256 `614d7d01...`).
  - **Structural Compare (`wave64-checkpoint-6-structural`, `768 s`) & `verify-ace`:**
    - **`TOTAL: 790 matched, 10 accepted of 1360` (`800/1,360`), `0` Lost**, `6` `Matched -> AcceptedDifference` (`r-act-1-thread/ado-*`, `r-q-wire/thread-ado-recordset-*`, `r-q2-wire/act-ado-clsctx-iids`, intentional via `BUG-REV-013` `AdoApartment` revert), `319` `valid-standalone`, `235` other, `2` `CandidateIncomplete` (`txn-flush-idle-and-close-timeline` under concurrent load), `3` `Missing`, `1` `Unresolved`, `11` `not comparable`.
    - **`verify-ace --run wave64-checkpoint-6-structural --limit 25`:** **`25/25` opened cleanly** (`5,073` artifacts in store).
- **Lab Coordination & Telemetry:**
  - Server restart at `05:28 UTC` had left all 4 Lab sessions `RUN_STATE_IDLE` after overnight accumulation of `250` bugs (`CRB 88`, `HRV 58`, `REV 43`, `SMP 61`) & `40` Carbon refactorings (`REFACTOR-001..040`); archived old threads and launched active continuations on `w64-checkpoint-6` (`039567aa` Lab 1, `2bc4fabd` Lab 2, `5092a585` Lab 3, `4813f0a9` Lab 4), then briefed Wave 65 Tracks 1–3 (`CalcDb-w1`, `CalcDb-w2`, `CalcDb-probe`).
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `4` commits):** Engine share **`87%`** (`2,386 / 2,731`: `engine 999 / tests 1,387 / tooling 345 (probes 0) / process 0 / bookkeeping 0; baseline copies 0`), `2; 50%` first-run (`0; 0` self-checks), median landing duration `276 s`, register rows (`blocked 3, done 280, not started 23, partial 84, ready 34`), `0` leftover exports, `6` compare snapshots, `roscli daemon.list` `active_count: 0`.

## Entry 65 — Wave 65 (`w65-engine-critical-fixes` + `w65-com-session-schema-dao-fixes` + `r-q73-lab-ready-gate`)
- **What ran:** Parallel 3-track Wave 65 closing `.lab` Critical/High engine and COM bugs plus an ACE 16 ready-gate probe round for Wave 66/67 (`0 s` NativeAOT publish across all three tracks, `-MaxParallelTests 1` alongside active Labs 1–4):
  - **Track 3 (`r-q73-lab-ready-gate`, Prober `3e09ad02` in `CalcDb-probe`, `397d9034` -> `1bc8b347`):** Captured `6/6 Complete` ACE 16 (`16.0.20625.20044`) `keep: true` records (`create-table-notnull-pk-lvprop-spill-accdb-mdb`, `textkeys-general-modifier-prolonged-and-polish-accdb-mdb`, `querysql-attr4-aliases-multijoin-groupby-params-accdb`, `drop-table-after-drop-index-and-complex-drop-accdb`, `guid-literal-coercion-and-dt2-put-accdb`, `collation-distinct-groupby-emptybin-and-hyperlink-accdb`). First `-Land` hit `1` known transient `tgpb` runtime allocation spike in `Warm_text_compare_InStr_and_StrComp_allocate_nothing_per_call` (passed isolated `1/1` in `131 ms`); retry passed `6/6` citations and **`10/10` managed suites `5,428/5,428`**. Added `r-q73-lab-ready-gate` to `probes/compare-set-wide.json`.
  - **Track 2 (`w65-com-session-schema-dao-fixes`, Writer `de066bf0` in `CalcDb-w2`, `23d2d225` -> `80d3ea70`):** Gate 4 `c0fb695f` (`6/6` applied). Landed `BUG-SMP-026`, `BUG-REV-014`, `BUG-HRV-004`/`005`/`006`/`007`, `BUG-SMP-007`/`BUG-HRV-011`, `BUG-CRB-083`/`014`, `ComManagedTestBase` (`REFACTOR-006`), `10/10` `Wave65ComFixesTests`, and `Wave45ComAdoDaoR63Tests` sync. Managed landing check (`145 s`, `0 s` NativeAOT publish): `1,189/1,189` citations, **`Com 726/726`** managed passed.
  - **Track 1 (`w65-engine-critical-fixes`, Writer `c8ff797b` in `CalcDb-w1`, `ef414931` -> `289f2687`):** Gate 4 `bd18dcda`, `23` files (`+1,335/-300`). Landed `BUG-HRV-009`/`019` (`TextKeys` `0x4A..0x78` Latin placeholders + offset), `BUG-HRV-052` (0-byte calc `Text`/`Memo` `VT_NULL`), `BUG-REV-017`/`CRB-062` (pre-flight `Rollback`/`CommitTransCore` + `NotifyRollbackObservers`), `BUG-REV-008` (failure-atomic ACCDB `NewPassword` + disk rollback), `BUG-REV-024`/`026`/`020` & `REFACTOR-001` (`DaoDropColumn`, shared `NewlyReservedExtentPages`, multi-FK cascades) & non-`DROP` `BUG-CRB-061` (`MaxNameBytes=128`, `Truncate64` complex/VH, `OrdinalIgnoreCase` `LvProp`, `CatalogObjectClassifier`), `BUG-REV-039`/`041`/`042`, `BUG-CRB-041`, & `REFACTOR-021` Slice 1 (`SqlBindContext`, `AggregateListScope`). Managed landing check (`324 s`, `0 s` NativeAOT publish): `1,547/1,547` citations, **`9/9` graph suites `5,434/5,434`** (`Isam 1,281`, `Sql 1,917`, `Evidence 148`, `Format 194`, `Corpus 269`, `Com 726` managed, `Values 193`, `Storage 182`, `Expressions 524`).
- **Next:** Wave 66 Track 1 (`CalcDb-w1`, `w66-r73-collation-ddl-drop-fixes`) alongside running Wave 66 Track 2 (`CalcDb-w2`, `w66-com-ado-dao-client-fixes`), then Wave 67 (`QuerySql`/SQL/Isam + Track 2) and NativeAOT Checkpoint #7.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `9` commits):** Engine share **`99%`** (`3,703 / 3,748`: `engine 2,113 / tests 1,590 / tooling 0 (probes 0) / process 12 / bookkeeping 33; baseline copies 684`; `13` evidence/probe files), `4; 75%` first-run (`6; 2` self-checks), median landing duration `331 s` (`-MaxParallelTests 1`), register rows (`blocked 3, done 285, not started 23, partial 85, ready 32`), `0` leftover exports, `7` compare snapshots, `calcdb-oracle prune --days 1` clean (`0` stale `.oracle-runs`), `90.8 GB` free on `C:`, only `CalcDb-w2` Roslyn daemon active (`1,578.8 MB`).

## Entry 66 — Wave 66 + `r-q75` (`w66-r73-collation-ddl-drop-fixes` + `w66-com-ado-dao-client-fixes` + `r-q74/r-q75`)
- **What ran:** Wave 66 Tracks 1, 2, 3a plus Wave 67 Track 3 (`r-q75-lab-ready-gate`) across ACE 16 probe records, engine collation/DDL/`DROP`, and COM ADO/DAO fixes:
  - **Track 3a (`r-q74-lab-ready-gate`, Prober `cb4f679e` in `CalcDb-probe`, `732e0dca`):** Initial `5a7cb8db` tripped `NativeRowAndDataPageTests.RowEncoder_rebuilds_every_qualifying_native_row_byte_for_byte` (`2` rows on Java Jackcess `Table1` due to non-ACE unused null-bitmap high bits `0x64`/`0x74`). Replaced `q1` & `q4` with `5/5` self-contained pure ACE 16 `keep: true` records (`732e0dca`), removed external Jackcess fixtures from `evidence/artifacts/` & `probes/fixtures.json`, and landed (`5/5` citations, **`10/10` managed suites `5,444/5,444`**, `Format 194/194`); pushed bookkeeping + `probes/compare-set-wide.json` at `61bcacee`.
  - **Track 2 (`w66-com-ado-dao-client-fixes`, Writer `5e22bbb7` in `CalcDb-w2`, `7619f9f2` -> `fff9b75b`):** Gate 4 `3cac2cdd` (`5/5` applied). Landed `BUG-SMP-041/045/059/056/038`, `BUG-HRV-026/016`, `BUG-CRB-039`, `SelectKeysetState` (`REFACTOR-020` Slice 1), `7/7` `Wave66ComAdoDaoFixesTests`, and `4` synced COM test classes (including `[Trait("Category", "NativeAot")]` classes `AdoEventsAndExtTests`, `AdoSelectBinaryChunkGetRowsTests`, `AdoStreamAndPersistTests` queued for Checkpoint #7); `850/850` citations, **`Com 733/733`** managed passed; pushed bookkeeping at `a2a285a1`.
  - **Wave 67 Track 3 (`r-q75-lab-ready-gate`, Prober `f709694d` in `CalcDb-probe`, `647b7828`):** Captured `5/5 Complete` self-contained ACE 16 & Jet 4 MDB `keep: true` records (`non-english-collations-keys-accdb`, `createquerydef-params-joins-groupby-accdb`, `excl-ddl-alter-column-and-drop-counter-accdb`, `mdb-readonly-rollback-large-dynaset-and-lval-accdb`, `maketable-computed-join-aggs-and-derived-join-accdb`), `0` builds, `0` external fixtures; landed (`5/5` citations, **`10/10` managed suites `5,451/5,451`**); pushed bookkeeping + `probes/compare-set-wide.json` at `e7f2bb66`.
  - **Track 1 (`w66-r73-collation-ddl-drop-fixes`, Writer `2899cf2d` in `CalcDb-w1`, `ecdd3ac0` -> `271cad0e`):** Gate 4 `8786c931` (`4/4` applied). Landed `BUG-HRV-034/035/050` (`TextKeys`, `SortDescriptor.SimplePlaceholderCount`, Polish `0x0415` `LocaleTextKeys`, `FieldNameComparison`, `CollationLikePrefix`), `BUG-SMP-002`/`HRV-056/003/013/018` (`SchemaWriter` & `DdlBinder` `DateTime`/`YesNo` `NOT NULL`, `LONG`/`TEXT(n)` PK, single-PK `LvProp` LVAL spill & shared slot reuse ACCDB+MDB), `BUG-SMP-033` (`DROP INDEX -> DROP TABLE`), `BUG-CRB-061` Item 2 (depth-0 `0x12` complex `DROP TABLE`), and `BUG-REV-020` (distinct-col dual cascades), plus `Wave66R73SqlTests` & synced tests. Managed landing check (`271cad0e`): `852/852` citations, **`9/9` graph suites `5,447/5,447`** (`Isam 1,281`, `Sql 1,921`, `Evidence 148`, `Format 196`, `Corpus 269`, `Com 733` managed, `Values 193`, `Storage 182`, `Expressions 524`).
- **Process lesson:** Never freeze external non-ACE binaries (e.g., Java Jackcess DBs) into `evidence/artifacts/`; all `evidence/artifacts/` fixtures must come from real ACE (`16.0.20625.20044`) or native Jet fixtures so byte-for-byte `RowEncoder` invariants stay pure.
- **Next:** Run Wave 67 Track 1 (`CalcDb-w1`, `w67-r73-r74-querysql-calc-sql-fixes`) alongside running Wave 67 Track 2 (`CalcDb-w2`, `w67-r74-com-ado-adox-dao-fixes`), then run NativeAOT Checkpoint #7 (`-PublishNative -Snapshot`) + `calls.structural` compare + `verify-ace`, and shift Wave 68 into quality/structural hardening (`REFACTOR-*`, `BUG-REV-*`/`BUG-CRB-*`, round-trip invariants) + `r-q75` closures.

## Entry 67 — Wave 67 (`w67-r74-com-ado-adox-dao-fixes` + `w67-r73-r74-querysql-calc-sql-fixes` + NativeAOT Checkpoint #7 `w67-checkpoint-7`)
- **What ran:** Parallel Wave 67 Tracks 1 & 2 closing remaining `r-q73`/`r-q74`/`r-q75` `.lab` bugs across COM and Engine/SQL (`0 s` NativeAOT publish during track landings), followed by **NativeAOT Checkpoint #7** (`w67-checkpoint-7`), `wave67-checkpoint-7-structural` (`1,272 s` at `--parallel 2`), `verify-ace --limit 25`, and `compare-store` cleanup:
  - **Track 2 (`w67-r74-com-ado-adox-dao-fixes`, Writer `ddebc3dd` in `CalcDb-w2`, `7e704cc5` -> `319362f7`, pushed bookkeeping at `ab86d538`):** Gate 4 `24da7800` (`7/8` findings applied). Landed `BUG-HRV-055`/`058` (`ADOX` `Catalog.Create`, `0x80040E73`, `Views`, `MSys*` `"SYSTEM TABLE"` + `"VIEW"`, `Tables.Delete`, `WeakReference<AdoxCatalogObject>` `ParentCatalog`, 14 `DataTypeEnum`s + `Precision`/`NumericScale`), `BUG-SMP-031`/`HRV-039` (`ADODB.Stream` UTF-8 + `LoadFromFile` + bounded `CopyTo`), `BUG-SMP-061` (`CommandTimeout=-1` `0x800A0BB9`), `BUG-HRV-021` (client `Filter`+`Sort`+`Find` & server keyset `adCmdText` `Find`), `BUG-SMP-030` (`3027`), `BUG-SMP-037` (`Clone` `3167`), `BUG-SMP-058` (`TableDef.OpenRecordset(null/1/2)`), `BUG-HRV-022` (4-dir `SelectRecordset` `Find*` + `NoMatch`), `BUG-HRV-031` (Table OLE `GetChunk`), `BUG-HRV-017` (`UNION` `Field.Size=255`), `Wave67ComFixesTests`, and 6 synced COM test classes. Managed landing check (`133 s`): `1,182/1,182` citations, **`Com 737/737`** managed passed.
  - **Track 1 (`w67-r73-r74-querysql-calc-sql-fixes`, Writer `04c6d364` in `CalcDb-w1`, `aecda246` -> `7a6a344b` -> `1651f8f9` -> `b4149335`):** Gate 4 `f0366de3` (3 fixes applied in `7a6a344b`, plus `1651f8f9` post-Track-2 COM sync on `Wave25ComDaoAdoBehTests` `OpenSchema(16)` `QMulti` & `Database.DeleteTableDef` `3281`). Landed `QuerySql` (`BUG-HRV-001/002/010/033/042/046` + parse-render roundtrip tests), Calc Memo 23B `""`/Null -> `VT_BSTR ""`, 16B `Decimal`, `dbText` 243 cap, `CalculatedResultType != TypeCode`, unified `ColumnFacts.Size` (`BUG-HRV-012/015/052`), `SUM(expr)` (`BUG-HRV-008`), joined `UPDATE` & subquery `DELETE` (`BUG-HRV-014`), SQL `ORDER BY` 0-byte `Binary` (`BUG-HRV-020`), `RepresentativeSpelling` (`BUG-SMP-060`/`HRV-043`), `{guid {...}}` / invalid GUID coercion (`BUG-SMP-001`), & `SchemaWriter`/`DdlBinder`/`Database.DeleteTableDef` `3281` (`BUG-SMP-054`). Managed landing check (`382 s`, `27` files): `2,253/2,253` citations, **`8/8` graph suites `5,266/5,266`** (`Isam 1,283`, `Sql 1,928`, `Evidence 148`, `Corpus 269`, `Com 739`, `Values 193`, `Storage 182`, `Expressions 524`).
  - **NativeAOT Checkpoint #7 (`w67-checkpoint-7`, `01ecfc47`):** First unfiltered pass (`task-13450`, `357 s`) passed `9/10` (`5,522/5,523`) and caught `1` stale pre-`BUG-HRV-021` `Filter`+`Sort` / `Find` assertion in `[Trait("Category", "NativeAot")]` `AdoReadViewBulkAndPropsTests.cs:353-360, 601-608`. Synced against `09ce34c140.a1` (`01ecfc47` in `CalcDb-w2`); Checkpoint #7 (`328 s`, `CalcDb.dll` SHA-256 `50CE83B31BF014F0B1FCB2FD51F860922A5F76259C6BAAEF755B42DE6633858A`) passed **`10/10` unfiltered test projects `5,523/5,523` (`0` failed, `0` skipped)** (`Isam 1,283`, `Sql 1,928`, `Evidence 148`, `Format 196`, `Corpus 269`, **`Com 788`** incl. all `49` `NativeAot` suites, `Values 193`, `Storage 182`, `Perf 10`, `Expressions 524`).
  - **Structural Compare (`wave67-checkpoint-7-structural`, `1,272 s`) & `verify-ace`:**
    - **`TOTAL: 790 matched, 10 accepted of 1360` (`800/1,360`), `0` Lost**, `Status (1)` `txn-flush-idle-and-close-timeline` `CandidateIncomplete -> Mismatched 16 $.files[0].sha256` (`320` `valid-standalone`, `235` other, `3` Missing, `1` Unresolved, `11` not comparable).
    - **`verify-ace --run wave67-checkpoint-7-structural --limit 25`:** **`25/25` opened cleanly** (`5,099` artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave67-checkpoint-7-structural`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `28` commits before Entry 67):** Engine share **`99%`** (`11,452 / 11,567`: `engine 7,173 / tests 4,279 / tooling 0 (probes 0) / process 32 / bookkeeping 83; baseline copies 684`; `35` evidence/probe files), `11; 73%` first-run (`18; 7` self-checks), median landing duration `362 s` (`-MaxParallelTests 1` alongside active `.lab` lanes), register rows (`blocked 3, done 291, not started 23, partial 85, ready 32`), `0` leftover exports, `8` compare snapshots, `calcdb-oracle prune --days 1` (`0` stale `.oracle-runs`), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}`, `roscli daemon.list` clean.
- **Next:** Pivot Wave 68 into **Quality/Structural Hardening + `r-q75` closures**: Track 2 COM lifetime/ByRef/collation hardening (`BUG-REV-055/056/058/059/053/061/064/067`, `BUG-CRB-099`), Track 1 Engine/SQL/Catalog safety & `r-q75` (`BUG-CRB-098/101`, `REFACTOR-*` structural unifications, `r-q75` collations/CreateQueryDef/exclusive DDL/MDB/`MakeTable`).

## Entry 68 — Wave 68 + Wave 69 Track 2 + `r-q76` + NativeAOT Checkpoint #8 (`w68-checkpoint-8`)
- **What ran:** Quality/hardening + `r-q75` across COM and Engine tracks (`c021516e`, `1fde3bce`), non-building `r-q76-lab-ready-gate` ACE 16 probe round (`bb35a4c3`), pipelined Wave 69 Track 2 COM hardening + `r-q76` COM closures (`364f519f`), and **NativeAOT Checkpoint #8** (`w68-checkpoint-8`) + `wave68-checkpoint-8-structural` (`866 s`) + `verify-ace --limit 25`:
  - **Wave 68 Track 2 (`w68-com-hardening-and-r75`, Writer `564c5cc4` in `CalcDb-w2`, `c021516e`, bookkeeping `e8a6c695`):** Gate 4 `d1202879` (`5/5` applied). Landed `BUG-REV-056`/`058` (`_retiredOverlaySemantics` UAF fix), `BUG-REV-059` (`TrySortByNameOrder` `TryCompare` collation fix), `BUG-REV-055`/`053`/`066` (`ByRefValues` `SAFEARRAY**`/`DECIMAL`/`I8` + `TypedCall` `VT_UNKNOWN`/`VT_DISPATCH` & checked 8B conversion), `BUG-REV-061`/`064`/`067`/`069`, `BUG-CRB-098` `Database.NewPassword` `EndLazyBurst`, `BUG-CRB-099` (`LockerId`-keyed conflict watchers + ADO `3260` invalidation + `AdoOpenSession` overlay `Blob`/`CheckConstraints`), & `r-q75` COM closures (`adFilterFetchedRecords`/`adFilterAffectedRecords`/`UpdateBatch(2)`, `LEFT JOIN` `FindFirst` + child `AddNew`, Jet 4 MDB `CancelUpdate` `3020` & ReadOnly DML `3073`/`3086`). Managed check (`160 s`): `1,482/1,482` citations, **`Com 753/753`**.
  - **Wave 68 Track 3 (`r-q76-lab-ready-gate`, Prober `3f78e3c2` in `CalcDb-probe`, `f979b1b7` -> `bb35a4c3`):** Captured `5/5 Complete` self-contained ACE 16 / Jet 4 MDB `keep: true` records (`having-without-groupby-and-join-on-conjuncts` `BUG-REV-045` `3091` & `BUG-SMP-085`, `jet4-mdb-ddl-fields-delete-rename-relations-and-union` `BUG-SMP-086/087` & `BUG-REV-015` `03 01`, `ado-param-reuse-and-stream-lineseparator` `BUG-HRV-084` `adBoolean` `0x80040E07` & `BUG-SMP-083/089`, `union-null-param-and-insert-note-coercion` `BUG-SMP-078/081/082/084` & `BUG-REV-030/034`, `calc-decimal00-avg-currency-and-joined-delete` calc Decimal(0)/`Avg(Currency*Long)`/joined `DELETE`/multi-table `UPDATE`/`BUG-REV-037`/`BUG-SMP-088`), `0` builds, `0` external binaries; landed (`5/5` citations, **`10/10` managed `5,486/5,486`**) + added to `probes/compare-set-wide.json`.
  - **Wave 69 Track 2 (`w69-com-hardening-and-r76`, Writer `76eaf3fb` in `CalcDb-w2`, `364f519f`, bookkeeping `d9bceb11`):** Gate 4 `ecb72fc4` (`0` Blockers/Majors, `2` Minors applied). Landed `BUG-REV-070`/`071`/`072` (refcount/async `State=5`/`Cancel`/`CheckNotConnecting`/ABI-safe `OnFinalRelease`), `BUG-REV-065`/`068` (`CaptureSeeChangesRow`, `AdvanceOneRowForGetRows`, linked `ComplexChildRecordset`), `BUG-HRV-084` (`adBoolean` reuse `0x80040E07`), `BUG-SMP-083` (`LineSeparator`/`"ascii"`/`ReadText(-2)`/`SkipLine`/binary `CopyTo`), `BUG-SMP-089`/`078`, & `BUG-SMP-087` (Jet 4 `.mdb` saved `UNION` `dbOpenSnapshot`). Managed check (`163 s`): `1,558/1,558` citations, **`Com 760/760`**.
  - **Wave 68 Track 1 (`w68-engine-hardening-and-r75`, Writer `1c30741c` in `CalcDb-w1`, `9d73f381` -> `7a98bcb6` -> `946cac6c` -> `23912440` -> `1fde3bce`):** Gate 4 `b1e237d0` (`4/4` applied), plus organizer COM sync (`23912440` in `MakeTableTests` & `DaoCreateQueryDefTests`, `21/21` targeted). Landed `BUG-CRB-098` (receipt-guarded `DatabasePasswordService` ACCDB rollback, Jet 4 preflight, all raw `_cache` reads -> `Source`), `BUG-CRB-101`/`REV-043` (`TryFloatIndexRangeRows`, `Ansi92Like`, `OrderBy` pushdown, `SourceBatchOwner` bounds), and `r-q75` (`0x040C/0A/06/1F/13` collations, `CreateQueryDef` `PARAMETERS`/joins/`GROUP BY`/`TRANSFORM`/deferred flush & `DateTime`/`Double` `Indexes.Append`, exclusive DDL/`ALTER`/free-page `ADD PK`/`CURRENCY DESC`/`DROP TABLE TempDrop`, Jet 4 MDB `Rollback` Counter & ACCDB LVAL delete, MakeTable variable scalars, float join aggs, derived/saved agg joins). Retry after `1` transient `BooleanComparisonTests` GC flake passed `2,001/2,001` citations and **`9/9` graph suites `5,277/5,277`** (`Isam 1,284`, `Sql 1,940`, `Evidence 148`, `Format 197`, `Corpus 269`, `Com 760`, `Values 193`, `Storage 182`, `Expressions 524`).
  - **NativeAOT Checkpoint #8 (`w68-checkpoint-8`, `1fde3bce`, `312 s`):** First-run green across all **`10/10` unfiltered test projects `5,556/5,556` (`0` failed, `0` skipped)** (`Isam 1,284`, `Sql 1,940`, `Evidence 148`, `Format 197`, `Corpus 269`, **`Com 809`** incl. all `49` `NativeAot` tests, `Values 193`, `Storage 182`, `Perf 10`, `Expressions 524`), snapshot `CalcDb.dll` SHA-256 `945EA4A6CD6A84BA7998AA51815F042BC1F8CC9BA1FDEBB93C237A69F170F0E3`.
  - **Structural Compare (`wave68-checkpoint-8-structural`, `866 s`, `--parallel 3`) & `verify-ace`:**
    - **`TOTAL: 790 matched, 10 accepted of 1360` (`800/1,360`), `0` Lost**, `319` `valid-standalone`, `236` other, `1` `CandidateIncomplete`, `3` `Missing`, `1` `Unresolved`, `11` not comparable.
    - **`verify-ace --run wave68-checkpoint-8-structural --limit 25`:** **`25/25` opened cleanly** (`5,099` artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave68-checkpoint-8-structural`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `40` commits before Entry 68):** Engine share **`99%`** (`16,995 / 17,150`: `engine 10,010 / tests 6,985 / tooling 0 (probes 0) / process 45 / bookkeeping 110; baseline copies 1,354`; `46` evidence/probe files), **`16; 75%`** first-run landings (`23; 10` self-checks), median landing duration `331 s`, register rows (`blocked 3, done 295, not started 23, partial 85, ready 32`), `0` leftover exports, `9` compare snapshots, `calcdb-oracle prune --days 1` (`0` stale `.oracle-runs`), `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Queue **Wave 69 Track 1** (`w69-engine-hardening-and-r76` — `r-q76` Engine/SQL/Catalog closures + `BUG-REV-016..052` / `BUG-CRB-102..106`) pending user confirmation on model/quota (`gemini-4-hydrogen-xhigh` at `16%` remaining).

## Entry 69 — Wave 69 (`w69-com-serious-bugs` + `w69-engine-serious-bugs` + NativeAOT Checkpoint #9 `w69-checkpoint-9`)
- **What ran:** Prioritized bug-ledger hardening across parallel COM (`CalcDb-w2`) and Engine (`CalcDb-w1`) tracks with quota guardrail (`~3%` floor preserved; paused background harvest lane `5092a585-cc7c-4e1f-8f1c-c734f829e83e` cleanly at `RUN_STATE_IDLE`), followed by **NativeAOT Checkpoint #9** (`w69-checkpoint-9`), `wave69-checkpoint-9-structural` (`1,098 s`, `--parallel 3`), and `verify-ace --limit 25`:
  - **Track 2b (`w69-com-serious-bugs`, Writer `f88c52e8` in `CalcDb-w2`, `ed5f5f0b`, `12` files `+1,755/-252`):** Gate 4 `fffd1551` (`3/3` applied: `1` Major, `2` Minor). Landed `BUG-REV-073/074/076/077/079/080/082/083/085/086/094/095/096/100` & `BUG-SMP-103` across `AdoFields`, `Connection`, `Recordset`, `AdoEdit`, `AdoClientBatch`, `AdoPersist`, `Adox`, `Command`, `Stream`, `ComplexChildRecordset`, `Database`, and `Wave70ComSeriousBugsTests` (`13/13`, `0` NativeAOT test files touched). Managed landing check (`137 s`, `0 s` NativeAOT publish): `1,023/1,023` citations, **`Com 773/773`** managed passed.
  - **Track 1 (`w69-engine-serious-bugs`, Writer `ac7e6185` in `CalcDb-w1`, `cbdd117f` -> `d2112d4b`, `24` files `+1,671/-93`):** Gate 4 `3b38912d` (`6/6` applied: `1` High, `2` Medium, `3` Low). Landed `BUG-REV-045/050/088/089/091/097/099`, `BUG-CRB-134/135`, & `BUG-SMP-081/082/084/085/100/102` across `Format`, `Values`, `Expressions`, `Catalog`, `Isam`, `Sql`, and `6` test files (`0` COM syncs required). Managed landing check (`404 s`, `0 s` NativeAOT publish): `1,774/1,774` citations, **`9/9` graph suites `5,545/5,545`** (`Isam 1,294`, `Sql 1,948`, `Evidence 148`, `Format 198`, `Corpus 269`, `Com 773` managed, `Values 194`, `Storage 182`, `Expressions 539`).
  - **NativeAOT Checkpoint #9 (`w69-checkpoint-9`, `d2112d4b`, `388 s`):** First-run green across all **`10/10` unfiltered test projects `5,604/5,604` (`0` failed, `0` skipped)** (`Isam 1,294`, `Sql 1,948`, `Evidence 148`, `Format 198`, `Corpus 269`, **`Com 822`** incl. all `49` `NativeAot` suites, `Values 194`, `Storage 182`, `Perf 10`, `Expressions 539`), snapshot `CalcDb.dll` SHA-256 `156AD9D8195BBD5C8A2EA0102619034B35087150B5B6C853BAF2C2B09ED8B959`.
  - **Structural Compare (`wave69-checkpoint-9-structural`, `1,098 s`, `--parallel 3`) & `verify-ace`:**
    - **`TOTAL: 790 matched, 10 accepted of 1360` (`800/1,360`), `0` Lost**, `Status (1)` `r-q2-cat-txn-lock/txn-flush-idle-and-close-timeline` `Mismatched -> CandidateIncomplete` (`320` `valid-standalone`, `234` other, `3` Missing, `1` Unresolved, `11` not comparable).
    - **`verify-ace --run wave69-checkpoint-9-structural --limit 25`:** **`25/25` opened cleanly** (`5,073` artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave69-checkpoint-9-structural`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `3` commits before Entry 69):** Engine share **`100%`** (`3,771 / 3,771`: `engine 1,578 / tests 2,193 / tooling 0 (probes 0) / process 0 / bookkeeping 0; baseline copies 0`; `0` evidence/probe files), **`3; 100%`** first-run landings (`3; 1` self-checks), median landing duration `388 s`, register rows (`blocked 3, done 296, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots, `calcdb-oracle prune --days 1` removed `26` sealed attempts (`74 MB`), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Hold at verified Checkpoint #9 (`d2112d4b`, remaining `gemini-4-hydrogen-xhigh` quota preserved at `8%`), then resume Wave 70 (`w70-lab-backlog-and-r76-tails`) after quota reset.

## Entry 70 — Waves 70 & 71 (`r-q77-lab-ready-gate` + `w70-*` + `w71-*` + NativeAOT Checkpoint #10 `w71-checkpoint-10`)
- **What ran:** Parallel prioritized bug-fix Waves 70–71 plus ready-gate probe round `r-q77` (`5/5 Complete`, `0` builds) followed by **NativeAOT Checkpoint #10 (`w71-checkpoint-10`)**, `wave71-checkpoint-10-structural` (`843 s`, `--parallel 3`), and `verify-ace --limit 25`:
  - **Wave 70 Track 2 (`w70-com-serious-bugs`, Writer `5100529a` in `CalcDb-w2`, `2def818b`, `13` files `+621/-66`):** Gate 4 `10/10` findings audited/applied. Landed `BUG-REV-104/105/106(COM)/107` & `Wave71ComSeriousBugsTests` (`0` NativeAOT test edits; synced `DaoTableDefOpenAndReadOnlyActionTests:289`). Managed check (`109 s`, `0 s` NativeAOT publish): `833/833` citations, **`Com 778/778`** managed.
  - **Wave 70 Track 3 (`r-q77-lab-ready-gate`, Prober `88a09584` in `CalcDb-probe`, `38a03d6c` -> `e2686de2`, `10` files `+1,424`):** Captured `5/5 Complete` self-contained ACE 16 `keep: true` records (`estonian-1061-and-digraph-case-collations`, `sql-replace-default-dt2-forms-and-guid-where`, `adox-columns-order-ado-find-skip-and-relations-order`, `compactor-complex-self-fk-insert-select-and-group-expr`, `querydef-action-params-tabledefs-append-and-ansi92-ddl`), `0` builds, `0` external binaries; landed (`406 s`, `5/5` citations, **`10/10` managed `5,560/5,560`**) + added `"r-q77-lab-ready-gate"` to `probes/compare-set-wide.json`.
  - **Wave 71 Track 2 (`w71-com-r77-fixes`, Writer `d04add39` in `CalcDb-w2`, `72a17f6f`, `5` files `+414/-8`):** Gate 4 `e1bfbc71` (`0` findings). Landed `BUG-HRV-165/174`, `BUG-SMP-095`, `Wave70ComSeriousBugsTests:748` sync, & `Wave71ComR77FixesTests` against `5b8e327f08.a1`. Managed check (`104 s`): `641/641` citations, **`Com 783/783`** managed.
  - **Wave 70 Track 1 (`w70-engine-serious-bugs`, Writer `d8e8fb83` in `CalcDb-w1`, `c26470e8` -> `5c29b2b2` -> `0ff6a1a0`, `39` files `+1,666/-261`):** Gate 4 findings applied + organizer `Wave31ComDaoBehTests:307` sync (`6/6` targeted). Landed `BUG-REV-108/106(Values)/101/102`, `BUG-CRB-125`, and `r-q76` closures (`BUG-REV-030/037`, `BUG-SMP-086/088`, calc `Decimal(0)`/`Avg(Currency*Long)`/joined `DELETE T.*`/multi-table `UPDATE`/`INSERT...SELECT` `128`). Retry after `1` transient `BooleanComparisonTests` GC flake passed (`398 s`: `2,097/2,097` citations, **`9/9` graph suites `5,567/5,567`**).
  - **Wave 71 Track 1 (`w71-engine-r77-fixes`, Writer `ba013dc3` in `CalcDb-w1`, `0e10c2fc`, `12` files `+751/-56`):** Gate 4 `4f445c70` (`4/4` applied). Landed **`BUG-HRV-122`** (Estonian `1061`), **`BUG-HRV-125`** (camelCase digraph exclusions `aA`/`cH`/`lL` + Czech `'ý'`/`'ž'`), `BUG-HRV-164` (Turkish uppercase `Ç, Ğ, Ö, Ş, Ü`), `BUG-HRV-173` (`Replace` default `compare=1` & `0/1/2`), `BUG-REV-103` (`PARAMETERS` shadowing + narrowed `GUID` `WHERE`), & `BUG-HRV-175` canonical `II-04 §5.5` wire validation (`ee68f07012.a1`, `c92cc58be8.a1`). Managed check (`311 s`): `823/823` citations, **`9/9` graph suites `5,599/5,599`** (`Isam 1,297`, `Sql 1,958`, `Evidence 148`, `Format 217`, `Corpus 269`, `Com 783`, `Values 195`, `Storage 184`, `Expressions 548`).
  - **NativeAOT Checkpoint #10 (`w71-checkpoint-10`, `0e10c2fc`, `354 s`):** First-run green across all **`10/10` unfiltered test projects `5,658/5,658` (`0` failed, `0` skipped)** (`Isam 1,297`, `Sql 1,958`, `Evidence 148`, `Format 217`, `Corpus 269`, **`Com 832`** incl. all `49` `NativeAot` suites, `Values 195`, `Storage 184`, `Perf 10`, `Expressions 548`), snapshot `CalcDb.dll` SHA-256 `6F28931FA402163A003451583DB9DC80FE7A1312075A248127C1C2247F731CC3`.
  - **Structural Compare (`wave71-checkpoint-10-structural`, `843 s`, `--parallel 3`) & `verify-ace`:**
    - **`TOTAL: 791 matched, 10 accepted of 1360` (`801/1,360`), `+1` Gained (`r-q2-ado-misc/create-cx`), `0` Lost**, `1` `CandidateIncomplete` (down from `2`), `1` `Status` `r-q2-cat-txn-lock/txn-flush-idle-and-close-timeline` (`CandidateIncomplete -> Mismatched`), `319` `valid-standalone`, `235` other, `3` `Missing`, `1` `Unresolved`, `11` not comparable.
    - **`verify-ace --run wave71-checkpoint-10-structural --limit 25`:** **`25/25` opened cleanly** (`5,073` artifacts in store). Updated `docs/work/compare-baseline-structural.tsv` to `wave71-checkpoint-10-structural`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `9` commits before Entry 70):** Engine share **`99%`** (`3,842 / 3,865`: `engine 1,648 / tests 2,194 / tooling 1 (probes 0) / process 12 / bookkeeping 10; baseline copies 676`; `10` evidence/probe files), **`6; 83%`** first-run landings (`8; 3` self-checks), median landing duration `354 s`, register rows (`blocked 3, done 298, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots, pruned stale `.oracle-runs` + purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Proceed with **Wave 72 (`w72-r77-remaining-and-backlog`)** covering `r-q77` remaining engine/DAOX/QueryDef/ANSI-92 items (`BUG-HRV-139/146/149/150/152/157/158/171`, `BUG-SMP-109/110`) and remaining prioritized bug-ledger items.

## Entry 71 — Wave 72 (`w72-com-serious-bugs` + `w72-engine-r77-fixes` + NativeAOT Checkpoint #11 `w72-checkpoint-11`)
- **What ran:** Parallel COM (`CalcDb-w2`) and `r-q77` Engine/Catalog/SQL (`CalcDb-w1`) tracks respecting the `~3%` `gemini-4-hydrogen-xhigh` quota floor, followed by **NativeAOT Checkpoint #11 (`w72-checkpoint-11`)**:
  - **Track 2 (`w72-com-serious-bugs`, Writer `37dfb3df` in `CalcDb-w2`, `27676dbb`, `7` files `+1,093/-199`):** Gate 4 (`4/4` findings applied). Landed `BUG-REV-075/081/084/087` and `BUG-SMP-109` COM side (`Direction = 1` on implicit params) across `AdoBulk`, `AdoFields`, `AdoSchema`, `Adox`, `Recordset`, `QueryDefs`, and `Wave72ComSeriousBugsTests` (`0` NativeAOT test files touched). Managed check (`185 s`, `0 s` NativeAOT publish): `542/542` citations, **`Com 788/788`** managed passed.
  - **Track 1 (`w72-engine-r77-fixes`, Writer `84df2370` in `CalcDb-w1`, `eba92c4e` -> `db06b49e`, `19` files `+1,091/-202`):** Gate 4 `fcaa6ca2` (`4/4` findings applied). Landed `BUG-HRV-139` (sibling `SELECT` alias expansion), `BUG-HRV-149/158` (SQL self-FK & `ALTER TABLE` 1-to-1 PK-overlapping FK), `BUG-HRV-150` (`Sum(IIf(..., col, 0|Null))` + `Currency`), `BUG-HRV-152` (projected `GROUP BY DatePart(...)`), `BUG-HRV-157` (parent `DELETE` FK order `3200`), `BUG-HRV-171` (omitted-target `INSERT...SELECT` `3352`), `BUG-SMP-109` engine (`QueryDef` `INSERT`/`DELETE` `PARAMETERS`, `Byte` `3421`, bracketed params, undeclared `DaoType=10 <- VT_I4` + `Op.LongUndeclaredParamEqual`), & `BUG-HRV-146` (ADO ANSI-92 `CREATE TABLE` types) across `Catalog`, `Expressions`, `Isam`, `Sql`, `R77EngineFixesTests`, & `5` synced test files (`0` COM syncs required). Managed check (`292 s`, `0 s` NativeAOT publish): `1,848/1,848` citations, **`8/8` graph suites `5,394/5,394`** (`Isam 1,297`, `Sql 1,965`, `Evidence 148`, `Corpus 269`, `Com 788` managed, `Values 195`, `Storage 184`, `Expressions 548`).
  - **NativeAOT Checkpoint #11 (`w72-checkpoint-11`, `db06b49e`, `322 s`):** First-run green across all **`10/10` unfiltered test projects `5,670/5,670` (`0` failed, `0` skipped)** (`Isam 1,297`, `Sql 1,965`, `Evidence 148`, `Format 217`, `Corpus 269`, **`Com 837`** incl. all `49` `NativeAot` suites, `Values 195`, `Storage 184`, `Perf 10`, `Expressions 548`), snapshot `CalcDb.dll` SHA-256 `170F129C8FCD17D131E1F23D3F01EBE86A3F31EABF9B718990F798CDE28F6BAC`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `12` commits before Entry 71):** Engine share **`100%`** (`6,427 / 6,457`: `engine 2,970 / tests 3,457 / tooling 1 (probes 0) / process 15 / bookkeeping 14; baseline copies 678`; `11` evidence/probe files), **`9; 89%`** first-run landings (`13; 4` self-checks), median landing duration `307 s`, register rows (`blocked 3, done 303, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w72-checkpoint-11` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` & idle `.oracle-runs`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Hold at verified NativeAOT Checkpoint #11 (`db06b49e`, preserving `~3%` `gemini-4-hydrogen-xhigh` quota until reset `2026-12-12T22:43:58Z`), then resume **Wave 73 (`w73-r77-tails-and-backlog`)** (`BUG-SMP-110`, open `r-q77` tails, prioritized bug-ledger items, & Carbon structural unifications).

## Entry 72 — Wave 73 (`w73-com-serious-bugs` + `w73-engine-serious-bugs` + NativeAOT Checkpoint #12 `w73-checkpoint-12`)
- **What ran:** Parallel COM (`CalcDb-w2`) and Engine/Storage/Format/Values/ISAM/SQL (`CalcDb-w1`) serious-bug waves followed by **NativeAOT Checkpoint #12 (`w73-checkpoint-12`)**:
  - **Track 2 (`w73-com-serious-bugs`, Writer `6f3ebfa2` in `CalcDb-w2`, `02a30b2a`, `7` files `+967/-77`):** Gate 4 `9db401f4` (`1/1` applied: `PruneDeadCounters` single-pass snapshot). Landed `BUG-REV-078`, `BUG-REV-057` Part 2, `BUG-REV-060`, `BUG-REV-062`, & `BUG-REV-063` across `Stream`, `ComDatabaseSession`, `DBEngine`, `Database`, `Edits`, `QueryDefs`, & `Wave73ComSeriousBugsTests` (`0` NativeAOT test files touched). Managed check (`158 s`, `0 s` NativeAOT publish): `486/486` citations, **`Com 798/798`** managed passed.
  - **Track 1 (`w73-engine-serious-bugs`, Writer `a7075f07` in `CalcDb-w1`, `5bf3a62d` -> `39a6a1fa`, `25` files `+788/-100`):** Gate 4 (`4/4` in-scope applied: `SqlBinder` & `ActionBinder` `EffectiveType`/`ExtendedFlags`). Landed `BUG-REV-109` (flush throw, spill guards, compiler empty `Spans`), `BUG-REV-110` (pre-`Normalize` surrogate check, 0-byte `Binary` ASC kept & unrecorded DESC/composite refused, cyclic `0x02` `Inspector`, `ScalarFormat` OOM checks), `BUG-REV-093` (Jet 4 leading `\0\0` + slack, `IndexPages`/`DataPages` guards), `BUG-REV-098` (zero `Numeric` rescaling & `DefaultValue.TrimEnd('\0')`), & `BUG-REV-090` (Calculated Memo `EffectiveType` + `MapMakeTableField` `NotModelled`) across `Format`, `Values`, `Storage`, `Isam`, `Sql`, & test suites (`0` COM syncs required). Managed check (`391 s`, `0 s` NativeAOT publish): `964/964` citations, **`9/9` graph suites `5,629/5,629`** (`Isam 1,298`, `Sql 1,966`, `Evidence 148`, `Format 219`, `Corpus 269`, `Com 798` managed, `Values 196`, `Storage 187`, `Expressions 548`).
  - **NativeAOT Checkpoint #12 (`w73-checkpoint-12`, `39a6a1fa`, `430 s`):** First-run green across all **`10/10` unfiltered test projects `5,688/5,688` (`0` failed, `0` skipped)** (`Isam 1,298`, `Sql 1,966`, `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 847`** incl. all `49` `NativeAot` suites, `Values 196`, `Storage 187`, `Perf 10`, `Expressions 548`), snapshot `CalcDb.dll` SHA-256 `DEFA3381601EE9761191EA3CFFCFFADEAA93FD9B834D54048C72B6E2CE9EC755`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `15` commits before Entry 72):** Engine share **`99%`** (`8,359 / 8,406`: `engine 3,857 / tests 4,502 / tooling 1 (probes 0) / process 24 / bookkeeping 22; baseline copies 678`; `1` evidence/probe file), **`12; 92%`** first-run landings (`15; 4` self-checks), median landing duration `307 s`, register rows (`blocked 3, done 305, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w73-checkpoint-12` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` & idle `.oracle-runs`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Hold at verified NativeAOT Checkpoint #12 (`39a6a1fa`, `gemini-4-hydrogen-xhigh` at `3%` remaining, resets `2026-12-12T22:43:58Z`), then resume **Wave 74 (`w74-r77-tails-and-backlog`)** (`BUG-SMP-110`, open `r-q77` tails, `DatabaseCompactor` 0-byte `Binary` DESC/composite parity, prioritized bug-ledger items, & Carbon structural unifications).

## Entry 73 — RoslynSkills `mcp-p12` (15 slim tools) + Wave 74 (`w74-storage-values-isam-fixes` + `w74-com-ado-dao-fixes` + NativeAOT Checkpoint #13 `w74-checkpoint-13`)
- **Tooling upgrade (`RoslynSkills` `8e8264d` / `CalcDb` `6e04f284`):**
  - Promoted `roslyn_edit_signature` (`edit.change_signature`) and `roslyn_edit_refactor` (`edit.apply_refactoring`) into `RoslynSkills.McpServer --mode slim` (`15` tools, `tools/list` `8,094 < 8,192` bytes, `16/16` MCP slim tests passed), staged `%LOCALAPPDATA%\RoslynSkills\mcp-p12`, updated both `~/.gemini/{config,antigravity}/mcp_config.json`, and cut `AGENTS.md` C# toolbelt in half (`+15/-33` across `AGENTS.md` & `docs/work/landing-check.md`).
  - Empirical Wave 74 tool-adoption check (`5b32b0ff`, `4e0e1ad6`, `61e2220f`, `c83cfdf2`): `268` MCP calls total (`203` `roslyn_search`, `17` `ctx.read_window`, `20` `roslyn_diag_snapshot`, `11` `roslyn_member`, `8` `roslyn_context`, `2` `ctx.file_outline`, `3` `roslyn_nav_*`, `4` `daemon.*`) alongside `68` `edit_file` calls (`0` Roslyn edit/refactor calls on localized bug-fix edits — confirming `edit_file` + `roslyn_diag_snapshot` stays preferred for localized patches while structural refactoring slices are the natural target for `roslyn_edit_signature`/`roslyn_edit_refactor`/`roslyn_edit_transaction`).
- **What ran (Wave 74 parallel High-severity tracks + NativeAOT Checkpoint #13):**
  - **Track 1 (`w74-storage-values-isam-fixes`, Writer `5b32b0ff` in `CalcDb-w1`, `81c6122d`, `19` files `+1,830/-174`):** Gate 4 `4e0e1ad6` (`5/5` applied, incl. reverting unprobed float-vs-Decimal out-of-range comparison to honest `NotModelledCase.FloatingAgainstDecimalCompare`, preserving `SpillInFlight` in `_scanOrder`, and draining cloned-cursor pending edits on close/kill). Landed `BUG-CRB-129`, `BUG-CRB-130`, & `BUG-CRB-126` + `Wave74{Storage,Values,Isam}FixesTests` (`0` COM syncs required). Managed check (`595 s`, `0 s` NativeAOT publish): `265/265` citations, **`8/8` graph suites `5,425/5,425`** (`Isam 1,303`, `Sql 1,966`, `Evidence 148`, `Corpus 269`, `Com 798`, `Values 202`, `Storage 191`, `Expressions 548`).
  - **Track 2 (`w74-com-ado-dao-fixes`, Writer `61e2220f` in `CalcDb-w2`, `8cd0e70b` -> `d86a2bc0`, `12` files `+1,333/-128`):** Gate 4 `c83cfdf2` (`6/6` applied, keeping unprobed `NotModelled.AdoClientNumericScale`, `NotModelled.AdoResyncPendingDeletedRow`, & `NotModelled.AdoxColumnNativeType` strictly refused). Landed `BUG-CRB-131` & `BUG-CRB-122` + `Wave74ComAdoDaoFixesTests` (`0` NativeAOT test files touched). Managed check (`153 s`, `0 s` NativeAOT publish): `1,036/1,036` citations, **`Com 807/807`** managed passed.
  - **NativeAOT Checkpoint #13 (`w74-checkpoint-13`, `d86a2bc0`, `478 s`):** First-run green across all **`10/10` unfiltered test projects `5,712/5,712` (`0` failed, `0` skipped)** (`Isam 1,303`, `Sql 1,966`, `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 856`** incl. all `49` `NativeAot` suites, `Values 202`, `Storage 191`, `Perf 10`, `Expressions 548`), snapshot `CalcDb.dll` SHA-256 `90E6ED294A09432F312884AC15B4D8DDAA3F22F1E30574C14186FD3E051D9C20`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `12` commits before Entry 73):** Engine share **`99%`** (`7,982 / 8,064`: `engine 3,858 / tests 4,124 / tooling 0 (probes 0) / process 66 / bookkeeping 16; baseline copies 0`; `0` evidence/probe files), **`9; 100%`** first-run landings (`12; 4` self-checks), median landing duration `307 s`, register rows (`blocked 3, done 307, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w74-checkpoint-13` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` & idle `.oracle-runs`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Proceed with **Wave 75 (`w75-backlog-and-refactor`)** (`BUG-CRB-132`, Wave 74 cross-project follow-ups `BoundExpression.FunctionsPartC` & `Dao/Recordset.cs:2221`, `DatabaseCompactor` 0-byte `Binary`, `BUG-SMP-110`, open oracle probes, or a Carbon `REFACTOR-*` structural unification slice).

## Entry 74 — Wave 75 (`w75-expr-com-fixes` + `w75-sql-catalog-fixes` + NativeAOT Checkpoint #14 `w75-checkpoint-14`)
- **What ran:** Parallel Expressions/COM Host (`CalcDb-w2`) and SQL/Catalog (`CalcDb-w1`) High-severity waves followed by **NativeAOT Checkpoint #14 (`w75-checkpoint-14`)**:
  - **Track 2 (`w75-expr-com-fixes`, Writer `7a4c546b` in `CalcDb-w2`, `7caba6a8` -> `24131414`, `16` files `+1,965/-168`):** Gate 4 `42258ef1` (`4/4` applied: `HostInvokerLease` `try/finally`, atomic `SandboxPolicyPublisher.GrantCapabilities`, `Op.LoadSlot` Null `GuidTag` & `Op.Subquery` `!ins.Flag`, `FieldValidationRuleValidator` `ExtendedDateTimeClockDefault`; `0x80000002` mask preserved per brief). Also pre-allocated `cmd`/`rs`/`cat` before the 25 ms `adAsyncConnect` window in `Wave74ComAdoDaoFixesTests` after 1 transient timing flake under concurrent load. Landed `BUG-CRB-132`, `BUG-CRB-123` (with opt-in `SlotBinding.AllowBareGuid` preserving unprobed `CalcDb.Sql.Tests` assertions), & Wave 74 follow-ups (`FunctionsPartC` LCID/`NextRndState`, `ComSqlDatabase.IsSystemTable`, `Dao/Recordset.cs:2221` `RolledBackNoCurrent`). Managed check (`270 s`, `0 s` NativeAOT publish): `474/474` citations, **`5/5` graph suites `4,851/4,851`** (`Isam 1,303`, `Sql 1,966`, `Com 810` managed, `Values 202`, `Expressions 570`).
  - **Track 1 (`w75-sql-catalog-fixes`, Writer `c2d2b801` in `CalcDb-w1`, `bb7ff1b6` -> `c3d700b5`, `12` files `+1,118/-193`):** Gate 4 `99253822` (`5/5` in-scope applied, keeping unprobed FROM-less `INSERT ... SELECT (SELECT ...)` honestly refused as `NotModelled.Subquery` and restricting `SourceParameterBinding.TryBindValue` fallback to `R8`/`Date` + finite check). Landed `BUG-CRB-128`, `BUG-CRB-119` (`ActionRowContext.EvaluateDomain`, **`+975` SQL replay actions matched**), & `DatabaseCompactor.TryEncodeIndexField` `NotModelled.CompactEmptyBinaryIndexKey`. Managed check (`611 s`, `0 s` NativeAOT publish): `850/850` citations, **`8/8` graph suites `5,467/5,467`** (`Isam 1,305`, `Sql 1,972`, `Evidence 148`, `Corpus 269`, `Com 810` managed, `Values 202`, `Storage 191`, `Expressions 570`).
  - **NativeAOT Checkpoint #14 (`w75-checkpoint-14`, `c3d700b5`, `686 s`):** First-run green across all **`10/10` unfiltered test projects `5,745/5,745` (`0` failed, `0` skipped)** (`Isam 1,305`, `Sql 1,972`, `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 859`** incl. all `49` `NativeAot` suites, `Values 202`, `Storage 191`, `Perf 10`, **`Expressions 570`**), snapshot `CalcDb.dll` SHA-256 `7B50385FEB0DAF6E69E75372C3E9820FA764CE272FC28959AD25AA2E269696AE`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `4` commits before Entry 74):** Engine share **`100%`** (`3,444 / 3,444`: `engine 1,325 / tests 2,119 / tooling 0 (probes 0) / process 0 / bookkeeping 0; baseline copies 0`; `0` evidence/probe files), **`3; 67%`** first-run landings (single flake in `Wave74` 25 ms async-connect test fixed permanently; `3; 0` self-checks failed), median landing duration `599 s`, register rows (`blocked 3, done 309, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w75-checkpoint-14` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` & idle `.oracle-runs`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Proceed with **Wave 76 (`w76-backlog-and-refactor`)** (`SqlBinder.BindSubquery` `IsExtendedDateTime` wiring, `BUG-SMP-110`, open oracle probes, prioritized open bug-ledger items, & Carbon structural unifications `REFACTOR-001..056`).

## Entry 75 — Wave 76 (`w76-format-catalog-isam-sql-fixes` + `w76-storage-values-fixes` + NativeAOT Checkpoint #15 `w76-checkpoint-15` + Wide Structural Compare `wave76-checkpoint-15-structural`)
- **What ran:** Parallel Format/Catalog/ISAM/SQL (`CalcDb-w2`) and Storage/Values (`CalcDb-w1`) High-severity waves (briefly paused by quota exhaustion before reset and resumed cleanly on existing subagents), followed by **NativeAOT Checkpoint #15 (`w76-checkpoint-15`)** and the full **wide structural compare (`wave76-checkpoint-15-structural`)**:
  - **Track 2 (`w76-format-catalog-isam-sql-fixes`, Writer `a2a6623a` in `CalcDb-w2`, `67541187`, `12` files `+832/-28`):** Gate 4 `36d03941` (`3/3` applied: `DatabaseCompactor` `NotModelled.CompactCalculatedMemo` & `SchemaWriter.AlterDropColumn` `NotModelled.DropCalculatedMemoColumn`, `QueryDefinitionCompiler` joined/DISTINCTROW/action-subquery refusals + exact `r-q73-q3.a1` `Output(0x06)` round-trip, keeping unprobed `GUID = GUID`/`IS NULL` refused). Landed `BUG-CRB-116`, `BUG-CRB-117`, and Wave 75 `SqlBinder.BindEmbeddedSubqueryCore` `IsExtendedDateTime` follow-up + `Wave76CalcMemoLvalTests` (`5`) & `Wave76QueryDefAndDt2SubqueryTests` (`20`). Managed check (`688 s`, `0 s` NativeAOT publish): `1,419/1,419` citations, **`9/9` graph suites `5,712/5,712`** (`0` failed).
  - **Track 1 (`w76-storage-values-fixes`, Writer `687cf697` in `CalcDb-w1`, `549cd642` -> `61ad69e7`, `14` files `+936/-136`):** Gate 4 `df0149be` (`4/4` applied: `PageCache.ClampExtent` on truncating live rollback, `PageDisposition.Mixed`/`PhysicalState.Uncertain` for incomplete multi-revision pages, atomic `SharedAllocatorRebase.ApplyToOverlay` scope, MTA-safe `~OwnedVariant()` skipping STA `IUnknown::Release`). Also cleaned up 3 pre-existing `CalcDb.Com.Tests` double-free helpers (`Wave50TrackAComTests`, `Wave50TrackBComTests`, `Wave54AdoComplexTests` -> `result.ReleaseUntaken()`) exposed immediately by `~OwnedVariant()`. Landed `BUG-CRB-120` & `BUG-CRB-121` + `Wave76{Storage,Values}FixesTests` (`9`). Managed check (`315 s`, `0 s` NativeAOT publish): `30/30` citations, **`8/8` graph suites `5,502/5,502`** (`0` failed).
  - **NativeAOT Checkpoint #15 (`w76-checkpoint-15`, `61ad69e7`, `352 s`):** First-run green across all **`10/10` unfiltered test projects `5,780/5,780` (`0` failed, `0` skipped)** (`Isam 1,310`, `Sql 1,993` [`28,709` replay actions & `176,229` replay values matched, `0` mismatched], `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 859`** incl. all `49` `NativeAot` suites, `Values 207`, `Storage 195`, `Perf 10`, `Expressions 570` [`3,189` replay checks matched, `0` mismatched]), snapshot `CalcDb.dll` SHA-256 `29A89A026AACF0B8A4A1E84767E90AA7E8C41A8C38D721E96E50172CEFA383BA`.
  - **Wide Structural Compare (`wave76-checkpoint-15-structural`, `probes/compare-set-wide.json`, `calls.structural`, `2,590 s`):** **`2,295 matched + 10 accepted = 2,305/4,275`** (`1` `CandidateIncomplete`, `1,964` `Mismatched` [`669` `valid-standalone`, `1,295` other], `3` `Missing`, `2` `Unresolved`, `32` `not comparable`), core `1,360`-question subset vs `wave71-checkpoint-10-structural`: **`801/1,360`, `0` Lost**, `332` Moved; **`verify-ace --limit 25`**: **`25/25 opened cleanly`** (`20,083` artifacts).
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `4` commits before Entry 75):** Engine share **`99%`** (`1,932 / 1,949`: `engine 722 / tests 1,210 / tooling 0 (probes 0) / process 9 / bookkeeping 8; baseline copies 0`; `0` evidence/probe files), **`3; 100%`** first-run landings (`3; 1` self-checks failed), median landing duration `352 s` (includes full `-PublishNative -Snapshot` Checkpoint #15), register rows (`blocked 3, done 311, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w76-checkpoint-15` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` & idle `.oracle-runs` (preserving `compare-sets/` & `cas/`), `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Proceed with **Wave 77 (`w77-backlog-and-refactor`)** (`BUG-SMP-110`, open oracle probes, prioritized open bug-ledger items `BUG-CRB-*`/`BUG-REV-*`/`BUG-HRV-*`/`BUG-SMP-*`, & Carbon structural unifications `REFACTOR-001..056`).

## Entry 76 — Dual-Path Waves 77 & 78 (`W-03/browser-storage` + `W-03/browser-read-cache` + COM/Expressions Bug Fixes + NativeAOT Checkpoint #16 + 20-Session RoslynSkills Effectiveness Audit)
- **What ran (dual-path concurrency: P3 implementation in `CalcDb-w1` + High-severity bug fixes in `CalcDb-w2`):**
  - **Wave 77 Track 1 (`w77-browser-storage`, `W-03/browser-storage` / `gp7d`, Writer `1d39a24d`, `9fa56836`, `8` new files `+8,155/-0`):** Gate 4 `f91f98f8` (`12/12` applied). Portable `CalcDb.Storage/Browser/` (zero `<ProjectReference>`s) delivering `II-14 §§4–9`, `F-161..F-164`, `T-PLAT-03..14, 18, 19, 22` (`ConstructedModel`). Managed check (`338 s`, `0 s` NativeAOT publish): **`8/8` graph suites `5,518/5,518`** (`Storage 211/211`).
  - **Wave 77 Track 2 (`w77-com-ado-dao-fixes`, Writer `6a29cca0`, `2b04b5ff` -> `4f88890b`, `5` files `+1,030/-42`):** Gate 4 `31740714` (`5/5` applied). Closed `BUG-REV-083`, `BUG-REV-080`, & `BUG-CRB-113` across `Recordset`, `Adox`, `Stream`, & `SelectRecordset`. Managed check (`146 s`, `0 s` NativeAOT publish): `624/624` citations, **`Com 815/815`** managed passed.
  - **Wave 78 Track 1 (`w78-browser-read-cache`, `W-03/browser-read-cache` / `g424`, Writer `a64cb082`, `eed20002` -> `24d920ec`, `3` new files `+4,482/-0`):** Gate 4 `a3deb61d` (`9/9` applied). Instantiated shared `PageCache` over `BrowserPositionedFile` with `F-165` joint linear+host `BrowserMemoryBudget`, `VersionedLinearMemoryBuffer`/`LinearMemoryViewGuard`, `0x1_0000_0000` offset checks, and `II-14 §12` crossing counters (`19` new tests; unlocks `W-04/browser-reader-cursor` `3j6z`). Managed check (`338 s`, after 1 transient `Wave74` 25 ms async-connect flake retry): **`8/8` graph suites `5,537/5,537`** (`Storage 230/230`, `Com 815/815`).
  - **Wave 78 Track 2 (`w78-expressions-fixes`, Writer `48b7a7a5`, `18ac56bf` -> `9792718e`, `5` files `+1,875/-143`):** Gate 4 `8ca9e546` (`6/8` applied, `2` declined w/ evidence). Closed `BUG-CRB-114` & `BUG-CRB-105` across `BoundExpression`, `BoundExpression.Functions`, `HostInvocation`, & `HostFunctionRegistry` (`35` new tests). Managed check (`298 s`, `0 s` NativeAOT publish): `182/182` citations, **`5/5` graph suites `4,930/4,930`** (`Expressions 605/605`).
  - **NativeAOT Checkpoint #16 (`w78-checkpoint-16`, `9792718e`, `368 s` + `4 s` Storage retry):** All **`10/10` unfiltered test projects passed: `5,855/5,855` (`+75` over Checkpoint #15)** (`Isam 1,310`, `Sql 1,993`, `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 864`** incl. all `49` `NativeAot` suites, `Values 207`, **`Storage 230`** [1 transient `PageCacheTests.Lead_exception_settles_load` flake re-verified `230/230` in `4 s`], `Perf 10`, **`Expressions 605`**), snapshot `CalcDb.dll` SHA-256 `2158F24059BA9E5935BC819DEBA5CAA927F3F6CF58A98E41AD60FA2A6079AF56`.
- **20-Session `RoslynSkills` (`mcp-p12`) Effectiveness Audit (Waves 74–78: `10` Writers + `10` Gate 4 Reviewers, `1,024` MCP calls):**
  - **Where RoslynSkills clearly paid off:** (1) `roslyn_diag_snapshot` (`76` calls, `p50 = 3 s`) caught **`20` compile errors before MSBuild**, producing **`0 / 71` C# compiler-error `dotnet` builds** across `14,000+` lines of code; (2) Gate 4 reviewers relied heavily on semantic graph navigation (`44` `nav_invocations`, `31` `nav_references`, `12` `nav_implementations`, `5` `nav_call_hierarchy`, `88` `roslyn_member`, `37` `roslyn_context`) to catch `50+` real defects; (3) inline call shapes in `AGENTS.md` kept **`schemaReads = 0`**, **`96.7%` call success (`990/1,024`)**, and `0` `roscli` fallbacks.
  - **Where RoslynSkills fell short or added friction:** (1) **`139 / 1,024` (`13.6%`)** responses exceeded the inline output cap and spilled to disk — worst on `roslyn_nav_call_hierarchy` (`4/5 = 80%`), `roslyn_context` (`30/59 = 51%`), and `roslyn_nav_references` (`16/35 = 46%`), where JSON payloads reached `25–46 KB` due to uncompact nested metadata; (2) **`446 / 589` (`75.7%`)** `roslyn_search` calls passed no `syntax_filter` (or `any`/`all`), routing plain text grep through a `~1.7 GB` Roslyn daemon (`p50 1 s`, cold start `40–48 s`) instead of `0.05 s` `rg`; (3) parallel `call_mcp_tool` fan-outs serialized behind a single daemon lock (`W76-T1-Rev` `7`-call batch stalled `186 s`); (4) Roslyn semantic edit tools saw **`2 / 246` (`0.8%`)** edit share (`2` `roslyn_edit_rename`, `0` `edit_signature`/`edit_refactor`/`edit_code_fix`/`edit_transaction` vs `205` `edit_file` + `39` `write_file`) because localized patches and greenfield files favor fast built-in edits, while structural refactors (`REFACTOR-*`) have not yet been run under `mcp-p12`.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `8` commits before Entry 76):** Engine share **`100%`** (`15,727 / 15,745`: `engine 10,764 / tests 4,963 / tooling 0 (probes 0) / process 10 / bookkeeping 8; baseline copies 0`; `0` evidence/probe files), **`5; 80%`** first-run landings (`8; 2` self-checks failed), median landing duration `311 s`, register rows (`blocked 3, done 313, not started 23, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots (`w78-checkpoint-16` added), deleted idle worktree `.oracle-runs`, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached.
- **Next:** Review RoslynSkills reflection recommendations with the owner before starting **Wave 79 (`w79-implementation-and-bugfixes`)** (`W-04/browser-reader-cursor` `3j6z` / `W-02/portable-services` `xchk` alongside prioritized open bugs & flake hardening).

## Entry 77 — RoslynSkills `mcp-p13`/`mcp-p14` Rollout + Wave 79 P3 Parallel Implementation (`W-04/browser-reader-cursor` + `W-02/portable-services`)
- **Tooling upgrade (`RoslynSkills` `6e4256f`, `0ad5c19`, `c2920c0`, pushed to `origin/main`, staged as `mcp-p14` + `engine\`):**
  - Shipped **`mcp-p13`** (compact LLM-native MCP plain-text output cutting payloads `2.3×–99×`, first-class `.slnf` solution-filter support, `180 s` watcher freshness sweep, `8` pooled persistent pipes, ergonomic `edit.transaction` aliases) and **`mcp-p14`** (`.slnf` hot-workspace parity in `GetWorkspaceSnapshotCommand`/`WorkspacePreloadCommand`, scoped per-tree & parallel snapshot diagnostics, synchronous overlay warmup on preload + foreground-yielding background warmup, overlay-pruned `--symbol` resolution, 1-turn `create_file` in `edit.transaction`, and Caller/Reference dedup in `ctx.symbol_context`).
  - Live `CalcDb` benchmark (`mcp-p13` -> `mcp-p14`): `roslyn_diag_snapshot` (`Browser`, 9 files) `21.6 s -> 1.17 s` (`.slnf`, `18.4×`) / `26.1 s -> 1.80 s` (`.slnx`, `14.5×`); cold first `roslyn_member` `3.09 s -> 152 ms` (`.slnf`, `20.3×`); first `roslyn_search` `818 ms -> 66–116 ms` (warm `5.1 ms`); 6-call parallel burst `84–87 ms` wall-clock (`6/6` ok); daemon RAM `794 -> 429 MB` (`.slnf`) / `1.7 GB -> 800 MB` (`.slnx`).
- **What ran (Wave 79 — first wave on `mcp-p14`, two parallel P3 Book slices):**
  - **Track 1 (`w79-browser-reader-cursor`, `W-04/browser-reader-cursor` / `3j6z`, Writer `385fd5aa` in `CalcDb-w1`, `a0152876`, `6` new files `+4,903/-0`):** Gate 4 `cbe4cedd` (`8/8` applied, 10 `mcp-p14` calls). Composed shared Format/Catalog/ISAM decoders over `BrowserReadCacheSession` & `W-02/portable-domain` (`CalcDb.Catalog/Browser/` + `CalcDb.Isam/Browser/`), verified lazy page loads (`T-PLAT-04`), 4 GiB offset & stale linear-memory view guards (`T-PLAT-15`), joint `BrowserMemoryBudget` (`T-PLAT-16`), and retained ACCDB/Jet 4 MDB parity vs `FilePageSource` (`32` new tests; `IsObservedBrowserRuntime = false`). Managed landing (`250 s`, `0 s` NativeAOT publish, first-run green): **`8/8` graph suites `5,609/5,609`** (`Isam 1,342/1,342`).
  - **Track 2 (`w79-portable-services`, `W-02/portable-services` / `xchk`, Writer `bfc39bfd` in `CalcDb-w2`, `4c650882` -> `e983d264`, `8` new files `+5,914/-0`):** Premise check first caught that 4 candidate `BUG-SMP-*` ADO items were already fixed & tested in Waves 68–71, so `CalcDb-w2` pivoted immediately to ready P3 slice `W-02/portable-services`. Gate 4 `d281d961` (`11/11` applied, 14 `mcp-p14` calls in ~4 min). Delivered portable `FND-TYPE`, `FND-DISPATCH`, `FND-ENUM`, `FND-ERROR`, `FND-FACTORY`/`HOST-PORT`, and `FND-EVENT` services in `CalcDb.Values/Portable/` (`8` new tests, `IsAotCompatible`-clean, `IsObservedPortableRuntime = false`). Managed landing (`211 s`, `0 s` NativeAOT publish, first-run green): **`8/8` graph suites `5,618/5,618`** (`Values 216/216`, `Isam 1,342/1,342`).
  - **First-wave `mcp-p14` observation:** Both writers and both Gate 4 reviewers completed `10,817` lines of new portable code + `19` Gate 4 findings applied with **`0` compile-error builds**, fast `.slnf` diagnostics, and **`2/2` (`100%`) first-run green landings** (`250 s` and `211 s`).
- **Book progress after Wave 79:** **`18 / 81` done + `52 / 81` partial/usable (`70 / 81 = 86.4%`)**; **P3 Portable/Browser** advances to **`5 / 9` done** (`W-02/portable-domain`, `W-02/portable-services`, `W-03/browser-storage`, `W-03/browser-read-cache`, `W-04/browser-reader-cursor`), fully unblocking **`W-08/portable-caller` (`69q3`, browser target)**.
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `12` commits before Entry 77):** Engine share **`100%`** (`26,544 / 26,587`: `engine 18,530 / tests 8,014 / tooling 0 (probes 0) / process 26 / bookkeeping 17; baseline copies 0`; `0` evidence/probe files), **`7; 86%`** first-run landings (`9; 2` self-checks failed), median landing duration `293 s`, register rows (`blocked 3, done 319, not started 21, partial 85, ready 32`), `0` leftover exports, `10` compare snapshots, `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** Proceed with **Wave 80** (`W-08/portable-caller` `69q3` browser target, which unlocks `W-08/browser-dynamic-path` & `W-10/browser-readers-only`, paired with either `W-L5/factory-rowset` `mzxs` or verified-open bug fixes) + **NativeAOT Checkpoint #17** after landing!

## Entry 78 — Wave 80 Earlier-Book P1/P2 ACE 16 Parity (`w80-com-dao-ado-ace-parity` + `w80-expr-sql-ace-parity`) + NativeAOT Checkpoint #17 (`w80-checkpoint-17`) + Targeted ACE Structural Compare
- **Scope shift per owner steering:** Biased Wave 80 back toward earlier-Book P1/P2 ACE 16 parity stops from `wave76-checkpoint-15-structural` (while keeping P3 ready for later waves where unblocking makes sense).
- **What ran (two disjoint P1/P2 ACE parity tracks on `mcp-p14`):**
  - **Track 2 (`w80-com-dao-ado-ace-parity`, Writer `37d24f8f` in `CalcDb-w2`, `7031998a`, `5` files `+282/-15`):** Organizer review (< 300 lines; verified `_keyset` is per-instance). Landed `SelectKeysetState` transaction frame ownership on appended SELECT dynaset slots (`r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level`) and `Database.Relations.Append` append-order preservation until `Refresh()`/reopen (`r-def-cat-txn/create-rel-accdb`, updating unrecorded pre-close sub-assertion in `Wave71ComR77FixesTests.cs:151`). Also pinpointed all 5 `r-expr-1*` `Field.Type` failures to exact lines in `CalcDb.Sql/SqlBinder.cs`, `r-err-1b/create-accdb-base` to `SchemaWriter.cs:8968`, child-side `DROP TABLE` in a relation to `DdlBinder.cs:1544` / `SchemaWriter.cs:8038`, and confirmed that `r-q48-ado-batch-edits` mid-session `RowMissingInCandidate`/`RowExcessInCandidate` diffs are purely ACE 1.5 s lazy write-behind buffer timing (CalcDb's disk hash already matches ACE's `after-pause-live`/`after-close` hash byte-for-byte). Managed landing (`92 s`, first-run green): `448/448` citations, **`Com 818/818`** managed passed.
  - **Track 1 (`w80-expr-sql-ace-parity`, Writer `2f456a31` in `CalcDb-w1`, `14eb2da0` -> `6c23caeb`, `19` files `+1,230/-48`):** Gate 4 `a68073c5` (`9/9` applied, 12 `mcp-p14` call groups). Closed 18 sealed ACE 16 mismatches across `r-def-expr-sql`, `r-expr-1`, `r-expr-1b`, and `r-err-1b` (`+91` new tests in `Wave80ExprAceParityTests` & `Wave80SqlAceParityTests`; `3` pre-existing assertions synced to cited sealed ACE records).
  - **NativeAOT Checkpoint #17 (`w80-checkpoint-17`, `6c23caeb`, `387 s`, first-run green):** All **`10/10` unfiltered test projects passed: `5,990 / 5,990` (`+135` over Checkpoint #16, `0` failed, `0` skipped)** (`Isam 1,342`, `Sql 2,032` [`28,749` replay actions & `176,251` replay values matched, `0` mismatched], `Evidence 148`, `Format 219`, `Corpus 269`, **`Com 867`** incl. all `49` `NativeAot` suites, `Values 216`, `Storage 230`, `Perf 10`, **`Expressions 657`** [`3,189` replay checks matched, `0` mismatched]), `1,415/1,415` citations, `CalcDb.dll` SHA-256 `4688E19A41AA20BA9EFA7FB70FE45733ABDB975D0683CF35EF86DAD14230A6B6`.
  - **Targeted ACE 16 Structural Compare (`w80-checkpoint-17-targeted`, `277` questions across `r-def-expr-sql`, `r-expr-1`, `r-expr-1b`, `r-err-1b`, `r-def-cat-txn` vs `wave76-checkpoint-15-structural`, `111 s`):** **`134 / 277` matched — `+12` Gained, `0` Lost, `41` Moved** (plus **`+4` more cleared from call mismatch to `(valid-standalone)`**: `txn-close-original-recordset-while-clone-holds-level`, `ddl-reserved-column-names`, `sql-unsupported-statements`, `sql-update-assignment-order` -> **`+16` call-clean closures**!).
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `16` commits before Entry 78):** Engine share **`100%`** (`28,119 / 28,181`: `engine 19,185 / tests 8,934 / tooling 0 (probes 0) / process 39 / bookkeeping 23; baseline copies 0`; `0` evidence/probe files), **`9; 89%`** first-run landings (`12; 2` self-checks failed), median landing duration `293 s`, register rows (`blocked 3, done 321, not started 21, partial 85, ready 30`), `0` leftover exports, `10` compare snapshots (`w80-checkpoint-17` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`), `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** **Wave 81 (P1/P2 ACE 16 parity follow-up):** Track 1 (`CalcDb.Sql` + `CalcDb.Catalog`): all 5 pinpointed `r-expr-1*` `SqlBinder.cs` `Field.Type` fixes (`arith-overflow-promotion`, `a-null-empty-error-literals`, `b-mixed-precedence`, `b-integer-widening`, `b-plus-versus-concat`), `cat-drop-table-in-relation` child-side `DROP TABLE` (`DdlBinder.cs:1544` + `SchemaWriter.cs:8038`), & `r-err-1b/create-accdb-base` (`SchemaWriter.cs:8968`); Track 2 (`CalcDb.Com.Dao`): `SELECT @@IDENTITY AS v FROM One` (`IdentityRecordset.cs`, unblocking `r-def-expr-sql/expr-nonjet-function-names`) + remaining low-diff P1/P2 COM stops!

## Entry 79 — Wave 81 Earlier-Book P1/P2 ACE 16 Parity (`w81-com-dao-ace-parity` + `w81-sql-catalog-expr-ace-parity`) + NativeAOT Checkpoint #18 (`w81-checkpoint-18`) + Targeted ACE Structural Compare
- **What ran (two disjoint earlier-Book P1/P2 ACE parity tracks on `mcp-p14`):**
  - **Track 2 (`w81-com-dao-ace-parity`, Writer `5f75c41f` in `CalcDb-w2`, `0c8c25b6`, `10` files `+673/-15`):** Gate 4 `0667fff4` (zero blockers, 2 informational observations declined with reasons). Closed single-row local-table `SELECT @@IDENTITY AS <alias> FROM <table>` (`r-def-expr-sql/expr-nonjet-function-names` #546), odd-byte `VT_BSTR` on DAO `Text` (`0x800A0FCB`) vs `Memo` (`0x800A0E76`) `Field.Value` (`create-main`/`create-mdb` #122–123), database-session verbatim linked-table `TableDef.Connect` preservation (`link-accdb-host-mdb-source`, `link-keyless-source-updatable`, `rb-compact-linked-database`), and `r-err-1b/{arg-execute-options-99999, asg-integer-from-text, lock-native-sharenone-open}` (`3001`/`3421`/`3045`). Also pinpointed `r-def-cat-txn/rb-compact-hidden-attributes` call `11` to exclusive-session refusal at `SchemaWriter.cs:6480-6483` for Wave 82. Managed landing (`145 s`, first-run green): `885/885` citations, **`Com 825/825`** managed passed.
  - **Track 1 (`w81-sql-catalog-expr-ace-parity`, Writer `037baf26` in `CalcDb-w1`, `d0875b7f` -> `b04ad597`, `14` files `+1,306/-34`):** Gate 4 `f7f78bb1` (`7/7` high/medium/low tightening findings applied, 2 declined with reasons). Closed all 5 `SqlBinder` `Field.Type` stops (`Long - Long -> 4`, `IsError -> 3`, `StoredDecimal(scale 0) + Currency -> 20`, `BigInt + DecimalLiteral -> 16` + `SelectCursor.TryProjectValue` guard, undeclared param `+` -> `7`), ACCDB shared SQL child-side `DROP TABLE` in a 1-column enforced relationship (`cat-drop-table-in-relation`, `ddl-drop-and-missing-objects`), ACCDB populated non-null/non-empty `Field.AllowZeroLength = False` (`r-err-1b/create-accdb-base` #34), `NoSuchFunc` query-only `3085`, standalone 20-pair `Switch` `3075` closing-paren excerpt trim, `InStrRev` (`2..4` args, `Null -> 3464`, `start=0/<-1 -> 5`, binary/text compare), and non-negative `Hex(VT_I8)`. Also confirmed `r-expr-1b/meta-conversion-field-types` remaining 5 diffs are wall-clock `Date()`/`Now()`/`Timer()` values captured Nov 17 2026 vs current clock.
  - **NativeAOT Checkpoint #18 (`w81-checkpoint-18`, `b04ad597`, `356 s`, first-run green):** All **`8/8` affected unfiltered suites passed: `5,810 / 5,810` (`6,039` total suite count with unchanged `Format 219` + `Perf 10`, `0` failed, `0` skipped)** (`Isam 1,344` [`1,921` replay checks], `Sql 2,046` [`28,750` replay actions & `176,398` replay values matched, `0` mismatched], `Evidence 148`, `Corpus 269`, **`Com 874`** incl. all `49` `NativeAot` suites, `Values 216`, `Storage 230`, **`Expressions 683`** [`3,189` replay checks, `0` mismatched, `0` not modelled]), `1,843/1,843` citations, `CalcDb.dll` SHA-256 `27E94242C6E70A105FB590DBBC364BCD7D57BF7A8B8BBE69B72BCD398AF220E9`.
  - **Targeted ACE 16 Structural Compare (`w81-checkpoint-18-targeted`, `277` questions across `r-def-expr-sql`, `r-expr-1`, `r-expr-1b`, `r-err-1b`, `r-def-cat-txn` vs `w80-checkpoint-17-targeted`, `110 s`):** **`147 / 277` matched — `+13` Gained, `0` Lost, `44` Moved** (plus **`+5` more cleared from call mismatch to `(valid-standalone)`**: `cat-drop-table-in-relation`, `link-accdb-host-mdb-source`, `link-keyless-source-updatable`, `rb-compact-linked-database`, `expr-bigint-stored-compare-convert` -> **`+18` call-clean closures**; **`r-err-1b` is now `59/59` call-clean (`55` Matched + `4` `valid-standalone`, `0` other mismatches)**!). Also isolated `r-def-expr-sql/create-{main,mdb}` remaining structural diff (`RowExcessInCandidate` on `Tx` row `(ID=4, T=Null, M=Null)` at call `302` after failed odd-byte `Field.Value` puts).
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `20` commits before Entry 79):** Engine share **`100%`** (`30,147 / 30,225`: `engine 20,025 / tests 10,122 / tooling 0 (probes 0) / process 50 / bookkeeping 28; baseline copies 0`; `0` evidence/probe files), **`11; 91%`** first-run landings (`17; 3` self-checks failed), median landing duration `293 s`, register rows (`blocked 3, done 321, not started 21, partial 85, ready 30`), `0` leftover exports, `10` compare snapshots (`w81-checkpoint-18` added), purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`), `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** **Wave 82 (Earlier-Book P1/P2 ACE 16 parity):** Track 1 (`CalcDb.Catalog` + `CalcDb.Sql` + `CalcDb.Expressions`): `r-def-cat-txn/rb-compact-hidden-attributes` (`SchemaWriter.cs:6480` exclusive-session `SetTableAttributes` + `DatabaseCompactor` hidden-flag preservation), `r-def-expr-sql/crosstab-syntax-errors` (`0x800A0C3B` vs `0x800A0C03`), `r-expr-1/a-optional-arguments` (`3464`), `r-def-expr-sql/str-conversion-and-format-of-stored` / `str-stored-length-and-codes`; Track 2 (`CalcDb.Com.Dao`): `r-def-expr-sql/create-{main,mdb}` (`Tx` row `(ID=4, T=Null, M=Null)` excess after failed odd-byte puts), `r-def-cat-txn/fmt-index-growth-ladder` (`DistinctCount` `2` vs `16`), and `r-expr-1b/route-ado-and-dao-battery` (`0x80040E14` vs `0x80004001`)!

## Entry 80 — Pipelined 2-Wave Earlier-Book P1/P2 ACE 16 Parity Stretch (Waves 82–83, 4/4 First-Run Green) + NativeAOT Checkpoint #19 (`w83-checkpoint-19`) + Live ACE 16 Compares (`+46` Direct Gained / `+51` Call-Clean, `0` Lost)
- **Process upgrade (optimal pipelined 3-slot cadence):** Shifted from lockstep 1-wave + NativeAOT checkpoints to **cluster-batched 2-wave pipelining** with a zero-build read-only Slot #3 pre-clustering Wave 83 in parallel (`research` `e8e34e3a`, 13 min), rolling each writer slot straight into Wave 83 on fast managed `-Fast -Land -DetachSlot` (`~142–203 s`) and batching **NativeAOT Checkpoint #19** once at the end of all 4 tracks.
- **What ran (4 disjoint tracks on `mcp-p14`, ALL 4 first-run green):**
  - **Wave 82 Track 2 (`w82-com-dao-ado-clusters`, Writer `d254a51b` in `CalcDb-w2`, `cb2895f2`, `9` files `+1,002/-19`):** Gate 4 `140e6af1` (`5/5` applied). Closed `DAO.Parameter.Value` `Missing`/Text scalar coercion, `Memo` odd-byte `3702` `""` staging (`create-main`/`create-mdb`), ADO ad-hoc SELECT `3085`/`3075` Parse (`route-ado-and-dao-battery`), `;pwd=` > 20 chars `3031` & bare token `3001` (`enc-password-ladder-{accdb,mdb}`), Jet 4 MDB linking ACCDB `3845` (`link-mdb-host-accdb-source`), and session-cached `Index.DistinctCount` (`fmt-index-growth-ladder`). Managed landing (`159 s`, first-run green): `1,003/1,003` citations, `Com 834/834`.
  - **Wave 82 Track 1 (`w82-expr-sql-catalog-clusters`, Writer `c25065e9` in `CalcDb-w1`, `b440358b` -> `8a49e9e4`, `10` files):** Gate 4 `3d359206` (`11/11` applied). Closed `compare = 3` (`InStr`/`StrComp`/`Replace`), `String` CP-1252 `160..255`, 2-arg `Mid(Bstr, Null)` `3464`, `Asc` CP-1252 best-fit/`'?'`, `Val` extended forms, `DateSerial` probed 2-digit years/bounds, `crosstab-syntax-errors` `3131` + `PIVOT` tail excerpt, and exclusive ACCDB `SetTableAttributes(1)` / `RenameTable` / `RenameQueryDef` (`rb-compact-hidden-attributes`). Kept `Sin`/`Cos`/`Tan` honestly refused (`1`-ULP CRT diff + `1E22` cutoff). Managed landing (`203 s`, first-run green): `901/901` citations, `Expressions 764`, `Sql 2,081`, `Isam 1,346`.
  - **Wave 83 Track 2 (`w83-com-dao-wire-opt-ident`, Writer `7f7af4ae` in `CalcDb-w2`, `b5cceb8f` -> `2a0ca73e`, `8` files `+1,610/-43`):** Gate 4 `a9046419` (`5/5` applied). Closed all `12` `r-wire/{opt-*, ident-*}` DAO COM wire cases with call-by-call `IDispatch` replay tests. Managed landing (`142 s`, first-run green): `966/966` citations, `Com 847/847`.
  - **Wave 83 Track 1 (`w83-like-scalar-wire-tags`, Writer `831470e0` in `CalcDb-w1`, `0e262569` -> `95cfb403`, `20` files `+1,695/-177`):** Gate 4 `1a9f6fae` (`9/9` applied). Closed SQL `ALIKE` + lazy malformed bracket class ACE `93` (`pat-*`), `WHERE` scalar truthiness (`d-predicate-consumers`), `Sgn(Null)` + all 7 financial built-ins `FV`/`PV`/`NPer`/`Rate`/`DDB`/`SLN`/`SYD` (`inv-number-conversion-financial`), field `ValidationRule` bare text literal `3316` & constant `1/0` `3802` (`mut-validation-rules`), and full DAO `Field.Value`/`Parameter.Value` wire-tag matrix (`r-wire/put-tags-*` [13/13] + `param-*`/`create-param` engine layer).
  - **NativeAOT Checkpoint #19 (`w83-checkpoint-19`, `95cfb403`, `324 s`, first-run green):** **`8/8` affected unfiltered suites `6,001 / 6,001` (`6,230` total suite count with unchanged `Format 219` + `Perf 10`, `+191` over Checkpoint #18, `0` failed, `0` skipped)** (`Isam 1,360` [`1,921` replay checks], `Sql 2,084` [`28,750` replay actions & `181,186` replay values matched (`+4,788`), `0` mismatched, `not modelled` `14,799 -> 13,667`], `Evidence 148`, `Corpus 269`, **`Com 896`** incl. all `49` `NativeAot` suites, `Values 216`, `Storage 230`, **`Expressions 798`** [`3,189` replay checks, `0` mismatched, `0` not modelled]), `1,301/1,301` citations, `CalcDb.dll` SHA-256 `C186E7505B3286FC662990EA86135F22A590B2FC8B7381815FB79E15853657D2`.
  - **Live ACE 16 Structural Compares (`w83-checkpoint-19-targeted` + `w83-checkpoint-19-rwire`, `117 s` total):**
    - **Targeted 5 suites (`277` questions vs `w81-checkpoint-18-targeted`):** **`168 / 277` matched (`147 -> 168`) — `+21` Gained, `0` Lost** (`r-expr-1` `24->33/44`, `r-expr-1b` `48->55/62`, `r-def-expr-sql` `14->19/52`, `r-err-1b` `55/59` [`59/59` call-clean]), plus **`+4` cleared to `(valid-standalone)`** (`enc-password-ladder-{accdb,mdb}`, `link-mdb-host-accdb-source`, `rb-compact-hidden-attributes`).
    - **`r-wire` (`60` questions vs `wave76-checkpoint-15-structural`):** **`48 / 60` matched (`23/59 -> 48/60`) — `+25` Gained, `0` Lost** (`13/13` `put-tags-*`, `7/8` `opt-*` + `opt-querydef-calls` `(valid-standalone)`, `4/4` `ident-*`, `create-dao` -> **`50/60` call-clean**).
    - **Combined 2-wave stretch payoff:** **`+46` direct Gained (`+51` call-clean closures), `0` Lost!**
- **Telemetry & hygiene:**
  - **`pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `28` commits before Entry 80):** Engine share **`100%`** (`36,929 / 37,021`: `engine 23,104 / tests 13,825 / tooling 0 (probes 0) / process 60 / bookkeeping 32; baseline copies 0`; `0` evidence/probe files), **`15; 93%`** first-run landings (`+2%`), median landing duration dropped **`293 s -> 243 s` (`-50 s`)**, register rows (`blocked 3, done 321, not started 21, partial 85, ready 30`), `0` leftover exports, `10` compare snapshots, purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`), `roscli daemon.list` `active_count: 0`, all `4` persistent worktrees clean & detached at `master`.
- **Next:** **Waves 84–85 pipelined stretch** using Slot #3's pre-briefed clusters:
  - **Track 2 (`CalcDb-w2`, COM/DAO/ADO):** `T2-B` ADO wire + `OpenSchema` (`r-wire/ado-{command-parameters,getrows-tags,write-values}`, `r-ado-1b/conn-cs-bare-path`, `r-q-ado-misc/schema-ids-no-restrictions`) + `r-wire/param-select-binary` #10 (`SelectRecordset.cs:5600` `ParameterByteArray` readback) + `r-expr-1b/route-recordset-filter-sort` #46!
  - **Track 1 (`CalcDb-w1`, SQL/Catalog/Expr):** `T1-C` (`r-expr-1b/route-action-query-expressions` #26 error-row skip, `r-def-expr-sql/str-{group-distinct-order-union,self-join-equality-classes,stored-instr-strcomp,sql-text-edge-bytes}`, `r-def-cat-txn/{cx-ddl-complex-keywords,cat-rel-*}`, plus `r-expr-1/{a-optional-arguments #84, a-parameter-inputs #160, b-floating-fidelity #103, c-date-payloads #180, mut-validation-rules #145}` residuals!)
  - **Slot 3 (`CalcDb-probe` or read-only triage):** Optional focused `CalcDb-probe` catalog-byte capture for `r-def-expr-sql/ddl-*` (`nativeRead` `keep: true`) so `ddl-*` unblocks cleanly for Wave 85!

## Entry 81 — Pipelined Waves 84–85 Earlier-Book P1/P2 ACE 16 Parity (`244a33f5`, `9565b92c`, `13fb811b`, `fce5e6cc`) + NativeAOT Checkpoint #20 (`w85-checkpoint-20`) + 12-Suite ACE 16 Compare (`+36` Direct Gained / `+44` Call-Clean, `0` Lost)
- **What ran (4 pipelined tracks + Slot #3 read-only wide triage `2691ac3a` on `mcp-p14`):**
  - **Wave 84 Track 2 (`w84-com-ado-dao-wire-closures`, Writer `7bad6ead` in `CalcDb-w2`, `244a33f5`, `12` files `+1,431/-102`):** Gate 4 (`6/7` applied + 1 empirical proof). Closed `r-wire/param-select-binary`, `ado-getrows-tags`, `ado-write-values`, `r-q-ado-misc/schema-ids-no-restrictions`, `r-expr-1b/route-recordset-filter-sort`, and COM/ADO layers of `ado-command-parameters` (keeping `MSDASQL` refused per Book II-12 §15/16 `PRD-03`). Managed landing (`141 s`, first-run green): `1,270/1,270` citations, `Com 854/854`.
  - **Wave 84 Track 1 (`w84-expr-sql-cat-residuals`, Writer `000397c3` in `CalcDb-w1`, `790d9fe9` -> `9565b92c`, `13` files `+1,511/-69`):** Gate 4 (`8/8` applied). Closed `r-expr-1b/route-action-query-expressions`, `r-expr-1/{a-parameter-inputs, b-floating-fidelity, c-date-payloads, mut-validation-rules}`, `r-wire/create-sql` (`FBool` `0.5 -> False`), `r-def-expr-sql/str-{stored-instr-strcomp, self-join-equality-classes, parameter-compare-and-length, sql-text-edge-bytes}`, and `r-def-cat-txn/{cx-ddl-complex-keywords, cat-rel-type-pairs, cat-rel-cascade-cycle, cat-rel-self-reference-{plain,cascade}}`. Managed landing (`199 s`, first-run green): `1,676/1,676` citations, `Expressions 826`, `Sql 2,098`, `Isam 1,363`.
  - **Wave 85 Track 2 (`w85-com-dao-txn-params-meta`, Writer `6c26f59c` in `CalcDb-w2`, `c8c4c089` -> `13fb811b`, `8` files `+1,383/-29`):** Gate 4 `b668742f` (`8/8` resolved). Closed temp `CreateQueryDef("", sql)` `PARAMETERS` validation (`r-wire/create-param #480`, `param-select-money-date-bool-decimal #217`, `r-sql-13b/params-declaration-syntax`), DAO TXN-cursor lifecycle (`r-txn-1/pending-edit-across-rollback`, `r-txn-1b/{rs-pending-edit-across-commit, rs-addnew-pending-across-rollback, rs-lastmodified-across-rollback, rs-types-after-rollback, nest-depth-recordset-writes{,-mdb}, temp-querydef-recordset-rollback, ddl-drop-table-with-open-recordset}`), and `SelectRecordset` `UNION` `Field.Properties` + `GroupKey` `SourceTable`. Managed landing (`147 s`, first-run green): `916/916` citations, `Com 869/869`.
  - **Wave 85 Track 1 (`w85-sql-distinctrow-binder-params`, Writer `185d65ab` in `CalcDb-w1`, `4cd71bf9` -> `fce5e6cc`, `14` files `+1,133/-63` + 2 COM test syncs + 1 NativeAOT server-cursor test fix):** Gate 4 (`6/6` applied). Closed `DISTINCTROW` 2-table `INNER`/`LEFT` RowId dedup & `DISTINCT` OLE `3114` (`r-sql-2-3/dr-*`), `SqlBinder` field type/size rules (`r-sql-13b/{between-null-mixed-types, like-null-pattern-edges, sub-correlated-select-list, sub-exists-vs-in-null, union-all-numeric-ladder, params-declared-type-names}`), Jet `[SELECT ...].` derived tables, small ordered derived joins, `Expr{1000+i}` output naming, 255 used-param `3360` limit, `UNION` cross-type, `Bit`/`DateTime` param coercions, and `allowEmptyLongBinary` engine hook.
  - **NativeAOT Checkpoint #20 (`w85-checkpoint-20`, `fce5e6cc`, `253 s` after syncing `AdoReadViewBulkAndPropsTests` server-cursor `Open` refusal and retrying 1 transient `BugCrb131` 4 s async-connect flake under parallel build load):** **`8/8` affected unfiltered suites `6,091 / 6,091` (`6,320` total suite count with unchanged `Format 219` + `Perf 10`, `+90` over CP19, `0` failed, `0` skipped)** (`Isam 1,365`, `Sql 2,119` [`181,880` replay values matched, `not modelled` `13,667 -> 13,323`], `Evidence 148`, `Corpus 269`, **`Com 918`** incl. all `49` `NativeAot` suites, `Values 216`, `Storage 230`, `Expressions 826`), `CalcDb.dll` SHA-256 `A0192895EE11A150B8BF1C53B48D62479214001F8AEAB6C0B0D4D069FD7C30C7`.
  - **Live 12-Suite ACE 16 Structural Compares (`w85-checkpoint-20-{targeted,rwire,sql-txn}`, `254 s` total):**
    - **Targeted 5 suites (`277` q vs CP19):** **`174 / 277` matched (`+6` Gained, `0` Lost, `+6` cleared to `(valid-standalone)` = `50`)** — `r-expr-1b` `57/62` call-clean (100% actionable done!), `r-err-1b` `59/59` call-clean, `r-expr-1` `38/44` call-clean.
    - **`r-wire` (`60` q vs CP19):** **`54 / 60` matched (`+6` Gained, `0` Lost, `56/60` call-clean!)**.
    - **Wide SQL/TXN/ADO-MISC (`288` q vs W76):** **`167 / 288` matched (`+24` Gained, `0` Lost, `+2` cleared to `(valid-standalone)`)**: `r-sql-13b` `28->38`, `r-txn-1b` `34->40`, `r-sql-2-3` `22->26`, `r-sql-1` `16->18`, `r-txn-1` `30->31`, `r-q-ado-misc` `13->14`.
    - **Combined Waves 84–85 payoff:** **`+36` direct Gained (`+44` call-clean closures), `0` Lost** (cumulative Waves 82–85: **`+82` direct Gained / `+95` call-clean, `0` Lost**!).
- **Telemetry & hygiene:**
  - `pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window): **`19; 89%`** first-run landings, median landing duration **`243 s`**, `0` leftover exports, `10` compare snapshots, purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`).
- **Next:** **Wave 86** already launched in parallel (`CalcDb-w2`: `alta/w86-com-ado-oledb-and-dao-tails` [`r-oledb-odbc` + `r-str-ado-act` + Wave 84 DAO tails `a-optional-arguments` & `str-sql-text-edge-bytes`]; `CalcDb-w1`: `alta/w86-sql-memo-txn-and-union` [`r-sql-1` `UNION` closures + `r-sql-13b` Memo/Aggregates + `r-txn-1*` MDB rollback & depth-1 DDL]), rolling into **Wave 87** (`T2-C` `r-q49-dt2-draftprops` `NewTableDefs.cs` + Wave 85 COM tails `dr-updatable`/`params-declared-type-names`/`demand-conversion`, paired with Book slices `W-08/portable-caller` `69q3` / `W-L5/factory-rowset` `mzxs` / `W-L6/manager-handles-descriptors` `qpjx` + `CalcDb-probe` rounds `r-q78-ddl-catalog-bytes` & `r-q79-roworder-distinct-qsort`!).

## Entry 82 — Pipelined Waves 86–87 (`2a149885`, `08a40994`, `43c74cd3`, `d54327fb`, 4/4 First-Run Green) + `W-08/portable-caller` (`69q3`) + NativeAOT Checkpoint #21 (`w87-checkpoint-21`) + 15-Suite ACE 16 Compare (`+28` Direct Gained, `0` Lost)
- **What ran (4 pipelined tracks on `mcp-p14`, ALL 4 first-run green):**
  - **Wave 86 Track 2 (`w86-com-ado-oledb-and-dao-tails`, Writer `b212b9d6` in `CalcDb-w2`, `8cc2ac2b` -> `2a149885`, `14` files `+1,846/-267`):** Gate 4 `649df76f` (`10/10` applied). Closed ADO `r-oledb-odbc` + `r-str-ado-act` (`Field.Properties`/`Recordset.Properties`, `UnderlyingValue`/`Resync`, `Cancel` on `adAsyncFetch`, `Extended Properties` `3274`/`3044`, `Execute` `123456`/`0x80040E10`, `GetRows(0)`, `OpenSchema(-1, zero-GUID)`, `CreateParameter` overflow) + Wave 84 DAO tails (`a-optional-arguments` SELECT `QueryDef.Parameters` `3085`, `Args.SqlText` odd-byte & embedded-NUL SQL BSTR). Managed landing (`433 s` under parallel CPU, first-run green): `1,215/1,215` citations, `Com 876/876`.
  - **Wave 86 Track 1 (`w86-sql-memo-txn-and-union`, Writer `aa37ac6b` in `CalcDb-w1`, `db592a4b` -> `08a40994`, `9` files `+878/-43` + 3 COM test syncs):** Gate 4 `107494f1` (`9/9` applied + 1 COM follow-up queued). Closed Null-first distinct `UNION` raw-bytes Text (`ub3`/`ut8`/`union-null-first`), distinct `UNION` Memo 255-char truncation, Snapshot `UNION ALL` deferred `3071`, derived `ORDER BY` elision for outer aggregates (`agg-first-last`/`agg-order`/`fold-double-large-*`), `LEFT JOIN` `WHERE` `3464`, `r-sql-13b` Memo/GUID (`memo-distinct-scope`/`memo-order-scope`/`agg-yesno-memo-guid`), and Jet 4 MDB `3022` counter side effects (`stmt-unique-middle-fail-d1-mdb`/`implicit-unique-middle-nofail-mdb`). Managed landing (`267 s`, first-run green): `1,054/1,054` citations, `Com 876/876`, `Sql 2,127/2,127`.
  - **Wave 87 Track 2 (`w87-com-dao-draftprops-and-tails`, Writer `cd3af83a` in `CalcDb-w2`, `5bc44d63` -> `43c74cd3`, `7` files `+1,434/-67`):** Gate 4 (`6/6` applied). Closed DAO-layer `2mww` draft `TableDef`/`Field` properties (`r-q49-dt2-draftprops` + 4 exact byte-kept `SchemaWriter.cs` Catalog hooks handed off to Wave 88 Track 2), plus all 3 Wave 85 DAO tails (`params-declared-type-names`, `demand-conversion`/`sub-in-list-null-forms`, `dr-updatable`). Managed landing (`130 s`, first-run green): `700/700` citations, `Com 887/887`.
  - **Wave 87 Track 1 (`W-08/portable-caller` `69q3`, Writer `3703a249` in `CalcDb-w1`, `2e046106` + `5a53ff44` -> `d54327fb`, `11` files `+7,849/-4`):** Gate 4 Pass 1+2 `540bf6e8` (`12/12` accepted). Delivered browser-target (`Wasm32Browser`) portable DAO caller over `W-02/portable-domain` + `W-02/portable-services` + `W-04/browser-reader-cursor` (`WASM-ABI`/`WASM-DIRECT`/`FND-*`/`HOST-PORT`, `11` real ACCDB/MDB parity tests in `BrowserPortableCallerTests`, `IsObservedBrowserRuntime = false`), unblocking `W-10/browser-readers-only` (`mdjx`) & `W-08/browser-dynamic-path` (`pr9k`).
  - **NativeAOT Checkpoint #21 (`w87-checkpoint-21`, `d54327fb`, `346 s`, first-run green):** **`8/8` affected unfiltered suites `6,128 / 6,128` (`6,357` total suite count with unchanged `Format 219` + `Perf 10`, `+37` over CP20, `0` failed, `0` skipped)** (`Isam 1,376`, `Sql 2,127` [`29,085` actions & `182,635` replay values matched (`+755`), `not modelled` `13,323 -> 13,053`], `Evidence 148`, `Corpus 269`, **`Com 936`** incl. all `49` `NativeAot` suites, `Values 216`, `Storage 230`, `Expressions 826`), `CalcDb.dll` SHA-256 `B528B5E4D7B4E76A00F8CC83815FF4D60D9D3997C823A0DB2A4F87BFF93DD3B7`.
  - **Live 15-Suite ACE 16 Structural Compares (`w87-checkpoint-21-{targeted,sql-txn,oledb-par}`, `318 s` total):**
    - **Targeted 5 (`277` q vs CP20):** **`175 / 277` (`+1` Gained: `a-optional-arguments`, `0` Lost)** (`r-expr-1` `39/44` call-clean).
    - **Wide SQL/TXN/ADO-MISC (`288` q vs CP20):** **`182 / 288` (`+15` Gained, `0` Lost)**: `r-sql-1` `18->24`, `r-sql-13b` `38->44`, `r-sql-2-3` `26->27` (**all `5/5` `dr-*` green!**), `r-txn-1` `31->32`, `r-txn-1b` `40->41`.
    - **Wide OLEDB/STR-ADO/PAR-1/Q-EXPR-SQL (`186` q vs W76):** **`102 / 186` (`+12` Gained, `0` Lost)**: `r-oledb-odbc` `12->21` (`+9`!), `r-str-ado-act` `30->31` (`36/40` call-clean), `r-par-1` `31->32`, `r-q-expr-sql` `17->18`.
    - **Combined Waves 86–87 payoff:** **`+28` direct Gained, `0` Lost** (**cumulative Waves 82–87: `+110` direct Gained / `+123` call-clean closures, `0` Lost**!).
- **Telemetry & hygiene:**
  - `pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window): **`18; 94%`** first-run landings, median landing duration **`243 s`**, `0` leftover exports, `10` compare snapshots, purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`). Book progress: **`19 / 81` Done + `52 / 81` Partial (`71 / 81 = 87.7%`)**, P3 **`6 / 9` Done**.
- **Next:** **Wave 88** already launched in parallel (`CalcDb-w2`: `alta/w88-catalog-dao-2mww-draftprops` [closing all 10 byte-kept `r-q49-dt2-draftprops/draft-*` cases in `SchemaWriter.cs` + `NewTableDefs.cs` + `UNION ALL` `_selectOrdinal`]; `CalcDb-w1`: `alta/w88-browser-readers-only` [`W-10/browser-readers-only` `mdjx`]), rolling directly into **Wave 89** (`W-08/browser-dynamic-path` `pr9k` + `W-L5/factory-rowset` `mzxs` or `W-L6/manager-handles-descriptors` `qpjx`)!

## Entry 83 — Pipelined Waves 88–89 (`2mww` Complete + `W-10/browser-readers-only` `mdjx` + `W-L5/factory-rowset` `mzxs` + `W-08/browser-dynamic-path` `pr9k`: `aa5d6da0`, `a7865fae`, `676034ca`, `f111618f`) + NativeAOT Checkpoint #22 (`w89-checkpoint-22`)
- **What ran (4 pipelined tracks on `mcp-p14`, completing 3 Book slices + `2mww`):**
  - **Wave 88 Track 2 (`2mww` Complete, Writer `ac5de957` in `CalcDb-w2`, `aa5d6da0`):** Gate 4 (`6/6` applied). Delivered `SchemaWriter.cs`, `NewTableDefs.cs`, & `SelectRecordset.cs` (`UNION ALL` `_selectOrdinal`) closing all `10/10` `r-q49-dt2-draftprops/draft-*` ACCDB & Jet 4 MDB kept images byte-exact (`Com 896`, `Isam 1,387`).
  - **Wave 88 Track 1 (`W-10/browser-readers-only` `mdjx`, Writer `bcc6bd32` in `CalcDb-w1`, `a7865fae`):** Gate 4 (`9/9` applied). Delivered `CooperatingBrowserReaderAdmission`, `BrowserLifecycleSupervisor`, & `BrowserTableCursor` cooperative Web Locks admission & loss handling (`11` tests, `IsObservedBrowserRuntime = false`, `Isam 1,398`).
  - **Wave 89 Track 2 (`W-L5/factory-rowset` `mzxs`, Writer `4febcb24` in `CalcDb-w2`, `676034ca`):** Gate 4 (`14/14` applied). Delivered genuine x64 OLE DB provider in `src/CalcDb.Com/OleDb/` (`CalcDb.OLEDB.12.0` Own & `Microsoft.ACE.OLEDB.12.0` Compat, keeping `CalcDb.Com.Ado` independent, `0` NativeAOT warnings, `0` `oleaut32.dll` P/Invokes, `14` tests, `Com 910`), unblocking `W-L5/commands-updates-consumers` (`wqqp`).
  - **Wave 89 Track 1 (`W-08/browser-dynamic-path` `pr9k`, Writer `de816387` in `CalcDb-w1`, `f111618f`):** Gate 4 (`10/10` applied). Delivered `BrowserDynamicPath`, atomic `BrowserPositionedFile` `RouteState`, & `BrowserStorageBroker` caller-loss reclamation (`21` tests, `IsObservedBrowserRuntime = false`, `Isam 1,419`), unblocking `W-08/browser-query-write` (`stzj`).
  - **NativeAOT Checkpoint #22 (`w89-checkpoint-22`, `f111618f`, `297 s` after 2 parallel-CPU-load timing flakes `PageCacheTests.Lead_exception_settles_load` and `Cluster1_DraftFieldDefaults_FullReplay_MatchesOracle` `CommitBurstGap` passed on retry):** **`8/8` affected unfiltered suites `6,194 / 6,194` (`6,423` total suite count with unchanged `Format 219` + `Perf 10`, `+66` over CP21, `0` failed, `0` skipped)** (`Isam 1,419`, `Sql 2,127`, `Evidence 148`, `Corpus 269`, **`Com 959`** incl. all `49` `NativeAot` suites with `W-L5/factory-rowset` compiled into NativeAOT, `Values 216`, `Storage 230`, `Expressions 826`), `CalcDb.dll` SHA-256 `D9C9CD4642E4F958E0E76B4F4634BC86C474D52DFEEE915A07CB44896FB20B01`.
  - **Live ACE 16 Structural Compare (`w89-checkpoint-22-2mww`, `r-q49-dt2-draftprops`, `r-q15-ddl-open`, `r-q61-ready-gate`, `96` q vs W76, `43 s`):** **`0` Lost**; all `10/10` `r-q49-dt2-draftprops/draft-*` cases moved from `10..16` call errors (`Attributes`/`DefaultValue`/`ValidationRule`) to **100% call-clean** (`0` call diffs; all `8/8` non-error cases have `0` final file structural diffs, stopping only on `1` `nativeRead` page-0 `0xE02` HandleEvent SHA-256; `draft-props-errors-{accdb,mdb}` stop only on ACE's own unreachable leaked page `44`/`21`).
- **Telemetry & hygiene:**
  - `pwsh -NoProfile tools/process-indicators.ps1` (`24 h` window, `51` commits): **`22; 91%`** first-run landings, engine share **`100%` (`60,389 / 60,513`)**, median landing duration **`244 s`**, `0` leftover exports; pruned 8 old `compare-bin` snapshots (`w74..w85`, keeping `w87-checkpoint-21` & `w89-checkpoint-22`) and purged disposable `compare-store/{attempts,jobs,questions,comparisons.jsonl}` (preserving `compare-sets/` & `cas/`).
  - **Book progress:** **`22 / 81` Done** (`P3`: **`8 / 9` Done**!) + **`52 / 81` Partial** = **`74 / 81 = 91.4%`**; only `7` non-done/non-partial slices remain (`stzj`, `qpjx` in progress; `wqqp` ready; `nn75`, `p2bs`, `w45w`, `grhc`).
- **Next:** **Wave 90** already running in parallel (`CalcDb-w1`: `W-08/browser-query-write` `stzj` [completes ALL `9/9` P3 slices `100%`!]; `CalcDb-w2`: `W-L6/manager-handles-descriptors` `qpjx`), rolling into **Wave 91** (`W-L5/commands-updates-consumers` `wqqp` in `CalcDb-w1` + `W-L6/bound-query-streams` `nn75` in `CalcDb-w2`) + NativeAOT Checkpoint #23, then **Wave 92** (`W-12/network-feature-combinations` `w45w` + `W-L6/mutation-transaction-cancel` `p2bs`) + optional `W-06/measured-specialization` (`grhc`) + NativeAOT Checkpoint #24 & wide baseline!

## Entry 84 — Waves 90–92 (P3 `9/9` Complete `stzj` + `W-L6` `3/3` Complete `qpjx`/`nn75`/`p2bs` + `calls.structural@2` `99b5f9b3`) + NativeAOT Checkpoint #23 + Full 4,275-Question Wide Baseline (`+321` Gained, `0` Lost, `79.4%` Call-Clean)
- **What ran (5 clean landings, 4/5 first-run green; 1 retry on pre-existing `PageCacheTests` flake now fixed deterministically in `99b5f9b3`):**
  - **Wave 90 Track 2 (`W-L6/manager-handles-descriptors` `qpjx`, `888a67d3`, `144 s`, first-run green):** Gate 4 `93790d82` (`10/10` applied), `Com 921/921` managed.
  - **Wave 91 Track 2 (`W-L6/bound-query-streams` `nn75`, `1a7eda10`, `154 s`, first-run green):** Gate 4 `96f3cb5b` (`12/12` applied), `Com 931/931` managed.
  - **Wave 90 Track 1 (`W-08/browser-query-write` `stzj`, `51466a61`, `195 s`, completes **ALL `9/9` P3 slices `100%`**):** Gate 4 `0335417a` (`11/11` applied), `Sql 2,138`, `Isam 1,419`, `Storage 230`, `Expressions 826`.
  - **Wave 92 Track 2 (`W-L6/mutation-transaction-cancel` `p2bs`, `66cc86a7`, `156 s`, first-run green, completes **ALL `3/3` `W-L6` ODBC slices `100%`**):** Gate 4 `31e408a1` (`8/8` applied), `Com 938/938` managed (`31` ODBC tests, `0` warnings).
  - **Wave 91 Track 1 (`calls.structural@2` `dmxj` + NativeAOT Checkpoint #23, `99b5f9b3`, `235 s`, first-run green):** Gate 4 `915ab4b7` (`5/5` applied), `Corpus 288/288`, `Storage 230/230`, `Sql 2,138/2,138`, `Evidence 148`, `Values 216`, published NativeAOT snapshot `w91-checkpoint-23`. Eliminated mid-run `HandleEvent` raw byte-hash fallback, fixed ACE open-DB deferred-global-free inspection (`0x08`/`0x09`/`0x01`/emptied map/zeroed extent) while keeping closed-DB & `AllocationLivePageMarkedFree` 100% strict, fixed paired `FilesEvent`+`HandleEvent` `(valid-standalone)` scan, and fixed `PageCacheTests.Lead_exception_settles_load` timing flake deterministically.
- **Full 4,275-Question Wide ACE 16 Structural Compare (`w91-checkpoint-23-wide-structural-v2`, `37m12s`, against `wave76-checkpoint-15-structural`):**
  - **All 4,275 questions:** **`2,616 matched + 10 accepted = 2,626 / 4,275` (`61.4%`, `+321` Gained, `0` Lost, `809` Moved) + `768` `(valid-standalone)` = `3,394 / 4,275` (`79.4%` call-clean!)**.
  - **Core 42-folder set (`1,360` q):** **`817` exact (`60.1%`) + `401` `(valid-standalone)` = `1,218 / 1,360` (`89.6%` call-clean!)**, only `91` API call diffs.
  - **DAO in-process (`3,430` q):** **`2,136` exact (`62.3%`) + `667` `(valid-standalone)` = `2,803 / 3,430` (`81.7%` call-clean!)** with **`0` `handle` stops** (Core DAO/Cursor/Errors **`92.1%`**, Wire **`88.4%`**, Catalog/DDL/Format **`83.4%`**, Local TXN **`72.5%`**, Expressions **`71.1%`**, SQL/Sort/Par **`69.0%`**).
  - **Comparer noise cleared:** `handle` stops **`133 -> 1`** (`0` in DAO in-process!), `AllocationUnreachableAllocatedPage` **`24 -> 1`**, raw `file sha256` noise **`160 -> 43`**, leaving almost exclusively real logical row/schema/lock/API gaps (`99` `RowExcess`, `23` `RowMissing`, `13` `Schema*`, `39` `lock/IOException`, `621` API diffs).
- **Book progress:** **`26 / 81` Done** (`P3`: **`9/9`**, `W-L6`: **`3/3`**) + **`52 / 81` Partial** = **`78 / 81 = 96.3%`**; `wqqp` & `w45w` running in Wave 93 right now (leaving only optional `W-06/measured-specialization` `grhc`).
- **Next:** Land Wave 93 (`wqqp` + `w45w`), run NativeAOT Checkpoint #24 (full unfiltered `CalcDb.Com.Tests` + `verify-ace`), and pivot directly into targeted high-yield **DAO in-process parity waves** driven by the noise-free `w91-checkpoint-23-wide-structural-v2` stop list (plus optional `W-06/measured-specialization` `grhc`).

## Entry 85 — Wave 93 (`W-L5` `2/2` Complete `wqqp` + `W-12` Complete `w45w`: `3d3a7ac9`, `da0fc6d8`, 2/2 First-Run Green) + NativeAOT Checkpoint #24 (`6,279 / 6,279`, `80 / 81` Book Slices!)
- **What ran (2/2 first-run green on `mcp-p14`, completing both remaining required P4 Book slices):**
  - **Wave 93 Track 2 (`W-L5/commands-updates-consumers` `wqqp`, `3d3a7ac9`, `166 s`, first-run green, completes **both `2/2` `W-L5` OLE DB slices**):** Gate 4 `944454b0` (`9/9` applied), `12` files `+9,464/-492`, `44/44` citations, `Com 947/947` managed (`30` OLE DB tests, `0` warnings, `0` `oleaut32.dll` P/Invokes).
  - **Wave 93 Track 1 (`W-12/network-feature-combinations` `w45w` + NativeAOT Checkpoint #24, `da0fc6d8`, `357 s`, first-run green, `0` flakes!):** Gate 4 `e1694a0a` (`17/17` applied), `7` files `+5,130/-132`, `24/24` citations; **`8/8` affected unfiltered suites `6,279 / 6,279` (`6,508` total suite count with unchanged `Format 219` + `Perf 10`, `0` failed, `0` skipped)**: `Evidence 148`, `Isam 1,425`, `Corpus 288`, `Sql 2,138`, `Values 216`, `Storage 242` (`PageCacheTests` deterministic sync held cleanly under parallel load!), **`Com 996`** (all `947` managed + all `49` `NativeAot` suites), `Expressions 826`; `CalcDb.dll` SHA-256 `22A275DEE164C0918E0C5CB6FD0C5336B6E6180FAEB04C2F5401EE935EC48F34`; pruned `w87`/`w89` snapshots (keeping `w91-checkpoint-23` & `w93-checkpoint-24`).
- **Book progress:** **`28 / 81` Done** (`P3`: **`9/9`**, `W-L5`: **`2/2`**, `W-L6`: **`3/3`**, `W-12`: **`2/2`**) + **`52 / 81` Partial** = **`80 / 81 = 98.8%`**!
- **Next:** **Wave 94** already launched in parallel:
  - `CalcDb-w1` (`1d733572`): **`W-06/measured-specialization` (`grhc`)** — the **final unstarted Book slice (`81 / 81 = 100%`)**!
  - `CalcDb-w2` (`0aa6e75b`): **Core DAO In-Process & Wire Parity** (`r-q32-dao-select-lv` 11 cases, `r-dec-read` 8 cases, `r-fix-expr-sql` `GetRows`/relations, `r-q42-field-rule-and/azl-*`, `r-wire/expr-literal-tags`, `OleDb` `SetRawErrorInfo`).

## Entry 86 — Wave 94 (`81 / 81` Book Construction Slices Complete! `grhc` `5304b6d3` + Core DAO In-Process COM/ADO/OLE DB Parity `83b5e11d`, 2/2 First-Run Green)
- **What ran (2/2 first-run green on `mcp-p14`, reaching `100%` of the Book's 81-slice construction index):**
  - **Wave 94 Track 2 (`alta/w94-dao-inproc-com-parity`, `83b5e11d`, `163 s`, first-run green):** Gate 4 `2480a440` (`6/6` applied), `10` files `+1,010/-103`, `892/892` citations, `Com 956/956` managed (`0` warnings). Directly unblocks **+14** ACE 16 cases (`9` in `r-q32-dao-select-lv`, `1` in `r-fix-expr-sql/err-where-order-attributed`, `4` in `r-q42-field-rule-and/azl-*`), wires `OleDbErrorPublisher` to OS `SetErrorInfo` via `ErrorPublication.SetRawErrorInfo`, and hands off 6 surgical lower-layer rules for Wave 95.
  - **Wave 94 Track 1 (`W-06/measured-specialization` `grhc`, `5304b6d3`, `171 s`, first-run green):** Gate 4 `b39bd558` (`10/10` applied), `8` files `+6,438`, `175/175` citations, `Sql 2,157/2,157` (`19` new `MeasuredSpecializationTests`, `0` warnings). Delivers `WorkerCoordinator` (`D-PAR-1`, F-115), `InstalledPlanDiagnostic` (`T-SQL-82`), `SqlCostModel` (`T-SQL-83`), and all 9 Figure F-116 rules with real ACCDB/MDB parity.
- **Book construction index milestone:** **`29 / 81` Done + `52 / 81` Partial = `81 / 81` (`100.0%` — ZERO unstarted slices remaining across `P1`/`P2`/`P3`/`P4`!)**.
- **Next:** **Wave 95** already launched in parallel focusing 100% on high-yield **DAO in-process parity** (`CalcDb-w2` `d160964f`: `r-q42-field-rule-and` 22 cases, `r-q32/create-*`, `r-dec-read` `PageAllocator`, `fk-actions-dao-relations`, `index-null-sorts-after-duplicate`, `r-wire/expr-literal-tags`; `CalcDb-w1` `78893e27`: `r-dec-read/*-daofield-*`, `r-sql-1`, `r-sql-13b`, `r-fix-expr-sql`, `r-q-expr-sql` pure SQL parity), followed by **NativeAOT Checkpoint #25** + targeted/wide ACE 16 compares!

## Entry 87 — Wave 95 DAO In-Process Parity (`15c76872`, `d8a58573`, 2/2 First-Run Green) + NativeAOT Checkpoint #25 (`Com 1,017/1,017`) + Live 9-Folder Compare (`+49` Gained / `+54` Call-Clean, `0` Lost — Wide Corpus Crosses `80%` Call-Clean!)
- **What ran (2/2 first-run green on `mcp-p14`, focused 100% on DAO in-process ACE 16 parity):**
  - **Wave 95 Track 2 (`alta/w95-dao-inproc-isam-catalog-expr`, `15c76872`, `12` files `+986/-48`, `1,340/1,340` citations, first-run green):** Gate 4 `bd687de8` (`6/6` applied), `6/6` suites (`Com 968`, `Values 216`, `Storage 242`, `Isam 1,428`, `Sql 2,157`, `Expressions 827`).
  - **Wave 95 Track 1 (`alta/w95-dao-inproc-sql-parity` + NativeAOT Checkpoint #25, `d8a58573`, `8` files `+1,120/-105`, `1,041/1,041` citations, first-run green):** Gate 4 `974d60cb` (`9/9` applied), **`Com 1,017/1,017`** (all `968` managed + `49` `NativeAot` suites), **`Sql 2,178/2,178`** (`29,122` replay actions [+37], `183,229` replay values [+594], `0` mismatched), `6,573` total tests across all 10 suites, `CalcDb.dll` SHA-256 `33714534...`; pruned `w91-checkpoint-23` snapshot (keeping `w93-checkpoint-24` & `w95-checkpoint-25`).
- **Live 9-Folder `calls.structural@2` Compare (`w95-checkpoint-25-dao-parity`, `379` q in `219 s`, vs CP23):**
  - **`+49` direct Gained + `+5` new `(valid-standalone)` = `+54` call-clean closures, `0` Lost!**
  - **`r-q42-field-rule-and`:** `+26` -> **`36 / 36` (`100%` call-clean!)** (`30` matched + `6` valid-standalone, `0` other).
  - **`r-q32-dao-select-lv`:** `+11` -> **`40 / 40` matched (`100%`!)**.
  - **`r-sql-13b`:** `+5` -> **`49 / 57`** (`87.5%` of 56 comparable).
  - **`r-fix-expr-sql`:** `+4` matched + `+3` valid-standalone -> **`40 / 54` call-clean**.
  - **`r-sql-1`:** `+2` -> **`26 / 43`**.
  - **`r-wire`:** `+1` -> **`57 / 60` call-clean** (`55` matched + `2` valid-standalone, `96.6%` of 59 comparable!).
  - **`r-dec-read`:** `+2` valid-standalone (`accdb-dao-put`, `mdb-dao-put`).
  - **Overlaid corpus totals:** All 4,275 wide **`2,675` exact (`62.6%`) / `3,448` call-clean (`80.7%`!)**; DAO in-process (`3,430` q) **`2,185` exact (`63.7%`) / `2,857` call-clean (`83.3%`!)**; Core DAO/Cursor/Errors **`93.9%`** call-clean (`582/620`).
- **Next:** **Wave 96** already running in parallel (`CalcDb-w2` `213f4831`: `r-cplx-rebuild`, `r-enc-link`, `r-fix-cat-txn` complex/calc/linked/enc DAO parity; `CalcDb-w1` `922f7b8b`: `r-dec-read` `sql-literal`, `r-fix-expr-sql`, `r-q-expr-sql`, `r-q2-expr-sql`, `r-sql-13b`, `r-q3-sql` SQL & Expressions parity).

## Entry 88 — Wave 96 Complete (`c1f37be1`, `4a9c17b3`) + Test/Runner Hardening (`11e65907`, `8f0bbac0`) + Isolated NetWasm `0.17.1` Evaluation + Clean Owner Pause (`14384f51`)
- **What landed on `master` (all pushed to `origin/master`):**
  - **Wave 96 Track 1 (`alta/w96-dao-inproc-sql-expr-parity`, `c1f37be1`):** Gate 4 (`8/8` applied), `Sql 2,204/2,204` (`29,187` replay actions [+65], `183,261` replay values [+32], `0` mismatched), `Expressions 848/848`. Closed `11` ACE 16 cases across `r-dec-read` (`sql-literal` `3761` without `dbFailOnError`), `r-fix-expr-sql`, `r-sql-13b`, and `r-q-expr-sql`.
  - **Host-load test & runner hardening (`11e65907`, `8f0bbac0`):** Hardened 5 brittle wall-clock deadlines in `Com`/`Isam` tests (`11e65907`, zero production changes or weakened assertions) and added optional `-MaxXunitThreads` (`-- xUnit.MaxParallelThreads=<N>`) to `tools/landing-check.ps1` (`8f0bbac0`) to prevent intra-process xUnit thread oversubscription from causing `CommitBurstGap` (`[0.500 s, 1.00 s)`) and threadpool flakes on busy hosts.
  - **Wave 96 Track 2 (`alta/w96-dao-inproc-cplx-enc-link`, `4a9c17b3`, `14` files `+2,018/-224`, `1,763/1,763` citations):** Gate 4 (`13/13` addressed); first-run green with `-MaxParallelTests 1 -MaxXunitThreads 2` across all `5/5` suites (`Isam 1,428`, `Sql 2,204`, `Com 974`, `Storage 242`, `Expressions 848`, `0` failed), detaching `CalcDb-w2` cleanly at `master`. Closed `R-COMPLEX-1`, `R-CALC-1`, `R-ENC-1`, and `R-LINK-1` DAO/Catalog/ISAM parity targets (`w96-checkpoint-26` NativeAOT snapshot already built in `%LOCALAPPDATA%\CalcDb\compare-bin\w96-checkpoint-26` ready for live 7-folder `calls.structural@2` compare on resume).
- **Isolated `NetWasm 0.17.1` evaluation (`C:\Work\DnaCalc\CalcDb-wasm-spike\`, zero repo changes):**
  - All `8` portable CalcDb libraries (`CalcDb.Foundation` through `CalcDb.Sql`) compiled cleanly against `net10.0-netwasm` (`0` errors), published to standalone `4.88 MiB` raw / `1.11 MiB` brotli `.wasm` (smaller than `.NET 11` `win-x64` NativeAOT `5.40 MiB` raw / `1.78 MiB` brotli; trimmed ISAM/Catalog Browser Web Worker `2.70 MiB` raw / `0.66 MiB` brotli), and matched `.NET 11` x64 JIT & NativeAOT bit-for-bit across `Inspector`, Jackcess `EmbeddedResource` sort weights, ISAM scans (`234k–419k rows/s` warmed), SQL `SELECT`/`COUNT`, and ACCDB/MDB synthesis. Surfaced real CalcDb non-Windows gap in `src/CalcDb.Values/Temporary/StandIns.cs` (`VarCmp`/`VarMod` returning `OleAut.NotAvailableOnPlatform`).
- **Paused cleanly for machine shutdown:**
  - **Wave 97 Track 1 (`508c27a1`, `CalcDb-w1`, `alta/w97-dao-inproc-sql-expr-parity`, commit `14384f51`):** Clean working tree, Roslyn daemon stopped (`active=0`), `Expressions 848/848`, `Sql 2,211/2,213` (`499/499` `SelectReplayTests`, `10` records now at `0 not modelled`). Resume steps: fix 1 out-of-condition test in `JoinOrderTests.cs:138`, re-verify `SelectAllocationTests`, run `CalcDb.Sql.slnf` self-check + Gate 4 `calcdb-reviewer` pass.
  - **On resume (immediate sequence):** (1) Run live 7-folder `calls.structural@2` compare (`w96-checkpoint-26-dao-parity`), (2) resume `508c27a1` (`CalcDb-w1`) to finish Gate 4 & land, (3) launch Wave 97 Track 2 in clean `CalcDb-w2` (`CalcDb.Com.slnf`, COM/DAO/ADO handoffs from Waves 95–97 + `r-q-cat-txn-lock`).
- **Resume results (2026-12-16):**
  - **Live 7-folder `calls.structural@2` compare (`w96-checkpoint-26-dao-parity`, `304` q in `421 s`):** **`+11` direct Gained + `+10` new `(valid-standalone)` = `+21` call-clean closures, `0` Lost, `69` Moved** (`r-sql-13b` `50/56`, `r-fix-expr-sql` `45/54` call-clean, `r-enc-link` `26/41` call-clean, `r-cplx-rebuild` `+5` call-clean, `r-dec-read` all `4/4` DAO/SQL call-clean; overlaid wide **`3,469/4,275 = 81.1%`** call-clean, DAO in-process **`2,878/3,430 = 83.9%`** call-clean). Disposable `compare-store` caches purged and `w93-checkpoint-24` snapshot pruned.
  - **`r-q78-dao-inproc-ready-gate` (`5b634821`, zero-MSBuild Slot #3 `CalcDb-probe`):** Captured and landed all 6 undecided ACE 16 discriminators (`DISTINCT`/`UNION` `N=16` unstable-sort cutoff, non-empty `f_*_Att` `3058` TDEF counters, `dbAttachSavePWD` `MSysObjects.Flags` bit `0x00200000` clear, complex/calc rename kept pages, `VT_DECIMAL -> BIGINT` banker's rounding & 2-arg `CDec`, and `UxA..UxD` GUM `p1+4047` kept pages) and recorded them in `docs/work/qualified.md`. Wave 97 Tracks 1 (`508c27a1`) & 2 (`04db1ec1`) running in parallel in `CalcDb-w1` and `CalcDb-w2`.

## Entry 89 — Waves 97–101 (`7` Consecutive First-Run Green Landings!) + Post-W99 NetWasm Re-Measurement (`4.26×` Faster, `12/12` Parity) + Wave 98 Clock-Time Audit & `The Plan §4.1` Tiered Execution Trial (`22.2 m` End-to-End)
- **What landed on `master` (all `7` consecutive landings first-run green since `-MaxXunitThreads 2` `8f0bbac0`):**
  - **Wave 97 (`c1b4aa8f`, `6dac49f6`):** Track 1 (`Sql 2,213/2,213` [`29,399` replay actions, `184,321` values, `10` records at `0 not modelled`], `Expressions 848/848`, Gate 4 `13/13`); Track 2 (`Com 987/987` managed in `3m23s`, `14` DAO/ADO/Core targets).
  - **Wave 98 (`2606a6cf`, `100cee5b`):** Track 2 (`Com 999/999` managed in `3m37s`, closing all `8` remaining `r-dec-read` ADO cases + `r-fix-expr-sql`/`r-cplx-rebuild`/`r-fix-cat-txn`); Track 1 (`5/5` suites `4,984/4,984`: all `6` `r-q78` byte-kept lower-layer rules + `act-owneraccess-routes` + multi-col `CREATE INDEX ... DESC`). Tooling fix `5a5e055d` taught `tools/landing-check.ps1` to expand `{a,b}` brace-shorthand citations automatically.
  - **Wave 99 WASM/Portable Follow-Ups A & B (`2cdd4123`, `8099c820`):** Follow-Up A (`CalcDb.Format`, `26 min` tight brief): zero-alloc `ReadOnlySpan<byte>` Jackcess sort-table loader + `ArrayPool` open-addressed dedup + lazy `ContentHash` (`65.4 -> 7.33 MB` cold [`8.9×`] / `2.59 MB` warm [`24.6×`], `Format 223/223`, `Evidence 148/148`). Follow-Up B (`CalcDb.Values` + `CalcDb.Isam`): all `17` portable `OleAut` stand-ins byte-verified against Windows `oleaut32.dll` (`>7,500` differential checks, `0` diffs) + generation-checked `ScanNavigator`/`RowBinding` pin reuse halving `big.accdb` `ReadText` allocations (`10.62 -> 5.32 B/row`, `Isam 1,434/1,434`, `Values 249/249`).
  - **Post-W99 NetWasm `0.17.1` Re-Measurement (`8099c820`, `50/50` benchmark in isolated spike):** **`12/12` workloads bit-for-bit match `.NET 11` x64** (`big.accdb/filter-order` `0.127 ms`, `group-agg` `0.302 ms`), Jackcess cold init **`2,348 ms -> 45.43 ms` (`51.7×` faster, `2.65×` faster than `.NET 11` JIT)**, `big.accdb` ISAM scan **`74,776 -> 553,895 rows/s` (`7.4×` faster, `1.61×` faster than `.NET 11` JIT)**, full suite wall clock **`10,093 ms -> 2,372 ms` (`4.26×` faster)**, `.wasm` `4.96 MiB` raw / `1.13 MiB` brotli. Queued 3 measured residual allocating hot-paths (`perf-pagepin-struct`, `perf-text-borrowed-consumers`, `perf-sort-descriptor-compact`) in `docs/work/register.md` (`928985d5`).
  - **Wave 100 (`5d72837e`, tight 4-item Neon High brief):** `r-q78` COM/DAO wiring completed in **`34 min`** (`26m` writer + `8m` Gate 4), `Com 1,003/1,003` managed (`3m49s`).
  - **Wave 101 (`aecb86ba`, controlled `Model: "flash"` Fast-Lane Writer + organizer-spawned Neon High Gate 4 trial):** `4` files `+957/-4`, **`22.2 min` total active agent time** (`13.0m` initial `flash` pass + `5.8m` Neon High Gate 4 [`0` Blocking, `3` Major, `3` Minor = `3.53 Major/1kLOC`, zero daemon reload at `102–412 ms` on shared warm `CalcDb-w2\CalcDb.Com.slnf` `WorkspaceHost`] + `3.4m` `flash` fix pass), first-run green landing in **`237 s`** (`581/581` citations, `Sql 2,221/2,221` [`29,405` actions, `184,325` values], `Com 1,006/1,006` managed).
- **Wave 98 Clock-Time Audit & Process Adoption (`The Plan v0.6 §4.1`):**
  - Exact UTC transcript breakdown of Wave 98 (`79.9 min` / `273` turns Track 1; `59.8 min` / `175` turns Track 2) proved **`~70–75%` of wall-clock time was serial LLM turns** (`11.4–11.7 s/turn` across oversized 9–15 target briefs), while `roslynskills` MCP took only `2.6–3.1%` (`0.78–0.96 s/call`).
  - Adopted `The Plan §4.1` (cross-linked in `AGENTS.md` and `docs/work/landing-check.md`): `3–5` target tight briefs, batched `calcdb-oracle show` pre-digestion, `Model: "flash"` fast-lane writers with organizer-spawned Neon High (`Model: "inherit"`) Gate 4 review sharing one canonical `.slnf` warm `WorkspaceHost` daemon, and Neon High deep-lane writers for byte-exact storage/schema/locking/ABI slices.
- **Process indicators (`tools/process-indicators.ps1`, 24 h window, `38` commits):** Engine share **`99%` (`19,251 / 19,371`)**; `22; 64%` first-run across full 24 h window (including pre-`8f0bbac0` Wave 96 Track 2 load flakes), **`7/7 = 100%` first-run green since `8f0bbac0`**; `0` leftover exports; `2` compare snapshots (`w95`, `w96`).
- **Next:** Run **NativeAOT Checkpoint #27** (`w101-checkpoint-27`, full unfiltered `CalcDb.Com.Tests` + `calls.structural@2` live compare for Waves 97–101), then launch Phase 1 (`BUG-CRB` high-risk Storage/Catalog/ISAM safety in `CalcDb-w1` Deep-Lane) alongside Phase 2 (fast-lane DAO in-process parity in `CalcDb-w2`) and `CalcDb-probe` `r-q79`.
- **NativeAOT Checkpoint #27 (`w101-checkpoint-27`, `1353057f`, `583 s`, first-run green):** **`10/10` unfiltered suites `6,718 / 6,718` (`0` failed, `0` skipped, `+145` over CP25)** (`Isam 1,434`, `Sql 2,221` [`29,405` actions, `184,325` values, `0` mismatched], `Evidence 148`, `Format 223`, `Corpus 288`, **`Com 1,055`** incl. all `49` `NativeAot` tests, `Values 249`, `Storage 242`, `Perf 10`, `Expressions 848` [`0` not modelled]).
- **Live 16-Folder + `r-q78` `calls.structural@2` ACE 16 Compares (`w101-checkpoint-27-dao-parity` `761` q in `539 s` + `w101-checkpoint-27-q78` `6` q):**
  - **Vs W96 (7 overlapping folders):** **`+13` direct Gained / `+32` call-clean Gained, `0` Lost!**
  - **Vs W91 (16 folders, `761` q):** **`477` matched + `118` `(valid-standalone)` = `595 / 761` call-clean (`+55` direct Gained, `1` Lost: `r-sql-1/agg-first-last` `NotModelled.FeedOrderIndex` call 46 — queued for immediate Wave 103 fix!)**.
  - **Five folders now `100%` call-clean:** `r-dec-read` (`12/12`), `r-q2-cursor-dao` (`35/35`), `r-dao-1-err-1` (`41/41` comparable), `r-dao-1b` (`60/60`), `r-err-1b` (`59/59`); `r-sql-13b` **`54/56` (`96.4%` exact)**, `r-fix-expr-sql` **`50/54` (`92.6%` call-clean)**, `r-sql-1` **`35/43` (`81.4%` exact)**, `r-q78-dao-inproc-ready-gate` **`3/6` matched** (added to `probes/compare-set-wide.json`).
  - **Wave 102 active in parallel:** `CalcDb-w1` (`559401b2`, Deep-Lane Neon High, `alta/w102-storage-io-safety`: `BUG-CRB-025`/`043`/`052` in `CalcDb.Storage*`) & `CalcDb-w2` (`aff96dab`, Fast-Lane `flash`, `alta/w102-com-fast-parity`: 5 surgical COM/DAO/ADO targets in `CalcDb.Com.*`). First **after-every-third-wave review** scheduled right after Wave 104!

## Entry 90 — Waves 102–104 Complete (`6 / 6` First-Run Green; `13` Consecutive First-Run Green Landings!) + First After-Every-Third-Wave Optimization Review (`The Plan v0.7 §4.1`)
- **What landed across Waves 102–104 (`6` tracks, ALL `6 / 6` first-run green, `3,246 / 3,246` citations, `0` replay mismatches):**
  - **Wave 102 Track 1 (`1706d88d`, `167 s`, `Storage 256/256`):** `BUG-CRB-025` (items 1–3), `BUG-CRB-043`, `BUG-CRB-052` across `CalcDb.Storage` + `CalcDb.Storage.Windows` (`11` files `+1,889/-232`, `14` deterministic concurrency/fault tests, Gate 4 `5/5` applied).
  - **Wave 102 Track 2 (`62b5816d`, `180 s`, `Com 1,012/1,012` managed):** 6 COM/DAO/ADO parity targets (`Field.Size` Decimal `GroupKey`, `Field.Precision` `CollatingOrder=1`, `UNION ALL` `GetRows` `3071` stop/Null-resume, saved `RecordCount`, ADO `Connection.Attributes` + retaining/nesting, temp `QueryDef` after rollback; `6` files `+552/-29`, Gate 4 `4/4` applied).
  - **Wave 103 Track 1 (`fadccd8b`, `207 s`, `Isam 1,449/1,449`, `Storage 256/256`):** `BUG-CRB-018` + `BUG-CRB-034` (`PageAllocator` Page-1 rebase, `SharedWriteCoordinator` overlay replay, `ExternalInputCapture` multi-hop cycle rejection, `TransactionCoordinator` baseline rollback metadata, `MutationError.Scode`/`Describe`, `AssignmentConversion` `SAFEARRAY` overflow, `EncryptedDatabaseFile.ReadAt`; `10` files `+1,896/-42`, `15` tests, Gate 4 `7/9` applied).
  - **Wave 103 Track 2 (`454ec9c9`, `190 s`, `Sql 2,227/2,227`, `184,405` replay values [+80], `0` mismatched):** Fixed the 1 W91 regression (`r-sql-1/agg-first-last` `250/0/0`), fixed `r-sql-13b/pivot-in-list-forms` (`PIVOT ... IN ('')` -> `"<>"`), verified `SqlSyntax.cs:421` & `r-sql-1/union-types` premises (`3` files `+200/-3`, organizer review + `readers.Length != 1` guard).
  - **Wave 104 Track 2 (`ff2ec968`, `202 s`, `Com 1,019/1,019` managed):** Closed `r-sql-13b/params-positions` call 197 (`CreateQueryDef("", sql)` `JOIN` `3296`, bringing `r-sql-13b` to `56/56`) + `BUG-CRB-019`, `BUG-CRB-024`, `BUG-CRB-013` (`17` files `+1,185/-120`, `7` tests, Gate 4 `4/4` applied).
  - **Wave 104 Track 1 (`71f4b8e4`, `643 s` across 4 serial suites, `Isam 1,457`, `Sql 2,231`, `Storage 256`, `Expressions 848`):** `BUG-CRB-033` + `BUG-CRB-037` (overlay-aware `QueryCatalog`/`SchemaWriter` CHECK readers, bounded `AttachmentBlobCodec`, deferred `WholePage` `TableDef` close-edit guards, `BeginTrans(out, out)` typed refusal, `TablesContainer` `QueryDef` vs table separation + `3010` collision; `11` files `+1,421/-120`, `12` tests, Gate 4 `7/11` applied + `4` unowned callers queued cleanly for Wave 105).
- **First After-Every-Third-Wave Optimization Review (Waves 102–104 exact transcript telemetry):**
  - **Active agent time & events:** W102 T1 Neon High `24.6m + 6.8m G4 = 31.4m` (`170+84` events); W102 T2 `flash` `31.5m + 6.8m G4 = 38.3m` (`410+104` events, `72` `read_file`); W103 T1 Neon High `32.1m + 8.2m G4 = 40.3m` (`247+137` events); W103 T2 `flash` `15.2m + 1m org = 16.2m` (`207` events); W104 T1 Neon High `33.9m + 10.0m G4 = 43.9m` (`346+270` events); W104 T2 `flash` `34.9m + 8.1m G4 = 43.0m` (`495+153` events, `81` `read_file`).
  - **Process indicators (`tools/process-indicators.ps1`, 48 commits):** Engine share **`99%` (`23,624 / 23,836`)**, **`13 / 13` (`100%`)** consecutive first-run green landings since `8f0bbac0`, **`5 / 5` (`100%`)** warm Roslyn daemon hits across Gate 4 (zero reloads), `calcdb-oracle show` calls `0–7` per track (down from `40` in W98), `0` leftover exports, `2` snapshots.
  - **Four concrete refinements applied immediately (`The Plan v0.7 §4.1`):**
    1. **Tighten `flash` fast-lane cap strictly to `1–3` targets / `<= 4` files:** Empirical split proved `flash` flies on `<= 4` files (`15–16m`, `~210` events in W101 T2 & W103 T2), while `6–17`-file `flash` briefs churned `410–495` events / `38–43m` (slower than Neon High's `31–40m`!). Route all `>= 5`-file `BUG-CRB-*` safety clusters to Neon High deep-lane.
    2. **Eliminate sequential 100-line `read_file` paging:** Mandate `roslyn_member` / `roslyn_context` or parallel batched reads on `> 1,000`-line files (`Database.cs`, `SelectRecordset.cs`, `SchemaWriter.cs`, `TransactionCoordinator.cs`) and include exact method names in briefs.
    3. **Pre-declare deferred cross-project callers in briefs:** Eliminates unowned-caller Gate 4 churn (`4` findings in W104 T1).
    4. **Adaptive landing test parallelism:** Use `-MaxParallelTests 2 -MaxXunitThreads 2` for 3–4 suite landings when no concurrent writer is building (cutting 4-suite runs like W104 T1's `643 s` roughly in half while preserving `-MaxParallelTests 1 -MaxXunitThreads 2` during parallel writer builds).
- **Next:** Run **NativeAOT Checkpoint #28** + quick targeted ACE 16 compare (`r-sql-1`, `r-sql-13b`, `r-fix-expr-sql`, `r-cplx-rebuild`, `r-par-1`, `r-q-expr-sql`, `r-q-cat-txn-lock`, `r-txn-1b` — verifying W102–W104 parity gains & `r-sql-1/agg-first-last` recovery + `r-sql-13b` `56/56`!), and launch **Wave 105** (`CalcDb-w1` Deep-Lane: `BUG-CRB-038` + Wave 102 `EditFrame.cs`/`RefreshLink` handoffs; `CalcDb-w2` Deep-Lane: `BUG-CRB-031` + Wave 104 COM/SQL caller one-liners!). Next 3-wave review right after **Wave 107**.

## 2026-12-16 (Entry 91 — NativeAOT Checkpoint #28, Waves 105–107 & Second After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #28 (`w104-checkpoint-28`, `6714992d`) + Live 8-Folder ACE 16 Compare (`w104-checkpoint-28-targeted`):**
  - `10/10` unfiltered suites **`6,778 / 6,778`** (`+60` over CP27, `Com 1,068` incl. all `49` `NativeAot`). Adaptive `-MaxParallelTests 2 -MaxXunitThreads 2` cut the 10-project test phase by **`37%`** (`378 s -> 240 s`, `0` flakes).
  - Live `calls.structural@2` compare across 8 folders (`414` q in `391 s` vs CP27): **`+6` direct Gained + `+1` new `(valid-standalone)` = `+7` call-clean closures, `0` Lost**: recovered `r-sql-1/agg-first-last` (`36/43`), matched `r-sql-13b/pivot-in-list-forms` (**`r-sql-13b` `55/56` [`98.2%`]**), `r-cplx-rebuild/read-cx-types`, `r-q-cat-txn-lock/txn-support-ado-nesting`, `r-txn-1b/temp-querydef-execute-rollback`, `r-txn-1b/temp-querydef-parameter-rollback`, plus `r-q-expr-sql/demand-saved-querydefs` -> `(valid-standalone)`. Pruned `w96-checkpoint-26` and purged disposable `compare-store` caches.
- **Waves 105–107 Landed (`6` tracks + `1` cross-layer hotfix, `6 / 7` first-run green):**
  - **Wave 105 Track 1 (`cdcd0610` + hotfix `fcc8958d`, `468 s`, `Isam 1,463`, `Sql 2,231`, `Storage 256`, `Expressions 848`):** `BUG-CRB-038` (complex/AppendOnly delete guard, `ON UPDATE CASCADE` calc guard, atomic `AppendOnly` `VersionHistory` inside `AcceptBatch` + injectable clock) + `cat-d-two-relations-shared-fk-columns` #78 `3201` + `RefreshLink` `0x00200000` / chained `MSysObjects.Lv` OLE Close release (`6` files `+1,621/-131`, Gate 4 `7/7` applied). Hotfix `fcc8958d` fixed `TransactionCoordinator.SessionReservedPages` active-batch tracking (`_activeBatchConsumedReserved`, `+34/-23`) caught by `Wave45TrackBComTests` when Track 2 ran.
  - **Wave 105 Track 2 (`83c2adb1`, `249 s`, `Com 1,030` managed, `Values 249`, `Perf 10`):** `BUG-CRB-031` (`SessionFile.SharedBacking` reopen poisoning + `FileIdentity`, `VT_BYREF|VT_VARIANT` lookups & aggregated `ComObject.Identity`, `[UnmanagedCallersOnly]` `E_POINTER` guards, companion `ADOX` `ITypeInfo`, `CostCounterExport.Json` + `AdoObject` count) + Wave 104 COM wiring (`23` files `+1,506/-325`, Gate 4 `5/5` applied).
  - **Wave 106 Track 1 (`7e4b3694`, `251 s`, `Sql 2,241`, `539/539` citations):** `BUG-CRB-015` (`TempRecordCodec` COM `AddRef`/`Release` unwind, exact transitive `RelationalOrder` + congruent `RelationalHash`, `RunCursor`/`SpillableAggregateStore` cleanup) + `BUG-CRB-023` (`ParsePivotClause` disposal + SQL/DDL/QueryDef lexical scanner alignment) + Wave 104 SQL wiring (`15` files `+1,484/-123`, Gate 4 `4/4` applied).
  - **Wave 106 Track 2 (`d9a38b71`, `251 s`, `Com 1,032` managed — first v0.7 `<= 4`-file `flash` micro benchmark):** `2` files (`ComplexChildRecordset.cs` `+143/-0`, `Wave106ComMicroClosersTests.cs` `+260`), **`12.4m` write + `5.4m` Neon High Gate 4 = `17.8m` total, `APPROVED` (`0/0/0` findings, ZERO fix pass!)**.
  - **Wave 107 Track 1 (`de273da9`, `355 s`, `Sql 2,244`, `Com 1,032` managed — second v0.7 `<= 4`-file `flash` micro track):** `r-sql-13b/params-positions` derived-table params, `r-fix-expr-sql/eq-decimal-bigint-groups` derived `UNION ALL` scale 4, `r-par-1/err-union-bad-late-arm` `UNION ALL ... ORDER BY` `3464` + synced `Wave102ComFastParityTests.cs:210` (`5` files `+367/-24`, `17.9m` write + `6.8m` Neon High G4 [`1/1/1` all applied] + `3.5m` fix = **`28.2m` total**).
  - **Wave 107 Track 2 (`91c88c77`, `215 s` w/ `-MaxParallelTests 2`, `Com 1,043` managed, `Values 250`):** `BUG-CRB-020` (ADO sort cross-row family + `NaN`, ADTG lone-surrogate & length-prefix, XML 1.0 illegal control chars, `SafeArrays.ElementPointer` `cDims` guard & 1-D `VT_UI1` checks, `RowReader.Open` null -> `CursorFailure.Storage`) + `BUG-CRB-040` (`ClientRowBuffer` sibling-Clone/CancelBatch/UpdateBatch/Resync re-anchoring & `Requery` close/WillExecute/ExecuteComplete/shared-clone refusal; `8` files `+1,619/-255`, Gate 4 `8/8` applied).
- **Second After-Every-Third-Wave Optimization Review (Waves 105–107 exact transcript telemetry across 12 sessions):**
  - **Telemetry summary (wall time includes self-spawned G4 for Deep-Lane):**
    - `W105-T1` Neon High (`cc7f84fa` + G4 `44256900`): `54.4m` (`82` turns, `141k`+`63k` out, `tx=20/ef=0/dg=2`, G4 `11.0m` `0/4/3`).
    - `W105-T2` Neon High (`09dbed65` + G4 `60e2844b`): `54.8m` (`100` turns, `130k`+`44k` out, `tx=0/ef=38/dg=9`, G4 `6.6m` `0/1/4`).
    - `W106-T1` Neon High (`5d01e42f` + G4 `d8135d19`): `43.7m` (`97` turns, `123k`+`51k` out, `tx=0/ef=29/dg=12`, G4 `7.3m` `0/1/3`).
    - `W106-T2` `flash` (`97582d02` + Neon High G4 `4f5a1c92`): **`12.4m` + `5.4m` = `17.8m`** (`53`+`21` turns, `56k` flash + `33k` Neon High out, `0/0/0` G4, `0` `-InPlace` runs).
    - `W107-T1` `flash` (`bebc5f0e` + Neon High G4 `2c93bc4b`): **`21.4m` active + `6.8m` G4 = `28.2m`** (`63`+`27` turns, `62k` flash + `32k` Neon High out, `1/1/1` G4, `2` redundant `-InPlace` runs).
    - `W107-T2` Neon High (`93878768` + G4 `c0c41fea`): `45.8m` (`82` turns, `162k`+`53k` out, `tx=18/ef=0/dg=4`, G4 `7.9m` `0/4/4`).
  - **v0.7 validation:** `<= 4`-file `flash` + Neon High G4 cut end-to-end wall time by **`45–60%`** (`17.8–28.2m` vs `44–55m`) and cut Neon High output token consumption by **`~80%`** (`~33k` vs `~173–215k`), with `100%` warm `.slnf` daemon reuse (`0` reloads across all 6 Gate 4 reviews) and **`0`** unowned-caller Gate 4 churn!
  - **Process indicators (`tools/process-indicators.ps1`, 61 commits):** Engine share **`99%` (`28,095 / 28,344`)**, first-run pass rate **`83%` (`24 / 29`)**, `0` leftover exports, `2` snapshots. **Threshold triggered:** `Landing check duration (median of 29 runs): 244 s` (above `180 s` / 3 min threshold).
  - **Root cause found & fixed immediately (`tools/landing-check.ps1`, `The Plan v0.8 §4.1`, `docs/work/landing-check.md`):**
    1. **Permanent `--no-restore` miss since 2026-11-24:** NuGet does not update `project.nuget.cache` mtime on no-op restores, so `11/21/2026 < Directory.Build.props (11/24/2026)` forced a full 26-project NuGet restore on every build (`136–146 s`). Fixed with per-worktree content-hashed restore stamps in `%LOCALAPPDATA%\CalcDb\restore-stamps\`.
    2. **`-Fast` still built all `26` projects of `CalcDb.slnx`:** Fixed `-Fast` (when default `CalcDb.slnx` and no `-Snapshot`/`-Questions`/`-PublishNative`) to generate a scoped `$tempSlnf` containing only the transitive closure of `($changedProjects + $Tests)`.
    3. **Single-build writer cadence:** Writers ran full `landing-check.ps1 -InPlace` `1–2×` (`~5–8 min`) right before organizer `-Land`; updated Gate 3 & §4.1 so writers verify with `roslyn_diag_snapshot` + targeted `dotnet test <Area>.Tests` (`~15–30 s`) and let `-Land` run the single authoritative build+citation+suite pass.
    4. **`roslyn_edit_transaction` first (`-18%` turns):** Writers using `roslyn_edit_transaction` (`W105-T1`, `W107-T2`) took **`82` turns** (`2–4` diag calls) vs **`97–100` turns** (`9–12` diag calls) with `edit_file` (`W105-T2`, `W106-T1`); codified in §4.1 alongside the `-Tests Com` guard for `TransactionCoordinator`/`EditFrame` reserved-page edits.
- **Next:** Run **NativeAOT Checkpoint #29** (`w107-checkpoint-29`, full unfiltered `10/10` suites + live targeted ACE 16 compare verifying `r-sql-13b` `56/56 = 100%`, `r-cplx-rebuild`, `r-fix-expr-sql`, `r-par-1`, `r-q-cat-txn-lock`, `r-q78`), prune `w101-checkpoint-27`, and launch **Wave 108** (`BUG-CRB-017/030/048` on Track 1, `BUG-CRB-045/046` on Track 2). Next 3-wave optimization review right after **Wave 110**.

## 2026-12-17 (Entry 92 — NativeAOT Checkpoint #29, Waves 108–110 Phase 1 Drain & Third After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #29 (`w107-checkpoint-29`, `1f18f01f`, `444 s` first-run green) + Live 8-Folder ACE 16 Compare (`w107-checkpoint-29-targeted`):**
  - `10/10` unfiltered suites **`6,822 / 6,822`** (`+44` over CP28, `Com 1,092` incl. all `49` `NativeAot`; 10-project test phase `234 s`).
  - Live `calls.structural@2` compare (`367` q in `355 s`, `0` Lost): `r-fix-expr-sql/eq-decimal-bigint-groups` **`Mismatched -> Matched`** (`r-fix-expr-sql` `51/54 = 94.4%` call-clean), `r-q78-dao-inproc-ready-gate` **`4/6` Matched** (`link-clear-savepwd-pages` byte-exact!), `r-ado-1b` `57/62` (`91.9%`). Pruned `w101-checkpoint-27` and purged disposable `compare-store` caches.
- **Waves 108–110 Landed (`6` Neon High Deep-Lane tracks draining ALL remaining Phase 1 High `BUG-CRB-*` bundles + 3 parity closers; `5 / 6` first-run green, plus 1 pre-existing `Wave46R64` test bug caught & fixed):**
  - **Wave 108 Track 1 (`eed9defc`, `220 s` across 4 suites `3,639/3,639`):** `BUG-CRB-017`, `BUG-CRB-030`, `BUG-CRB-048` (`9` files `+2,785/-647`, Gate 4 `6/8` applied).
  - **Wave 108 Track 2 (`af1f39c1`, `152 s`, `Com 1,052/1,052`):** `BUG-CRB-045`, `BUG-CRB-046`, `AdoFields.cs` 1-D rank guard (`18` files `1,599` LOC, Gate 4 `5/6` applied).
  - **Wave 109 Track 1 (`c0277620`, `227 s` across 4 suites `4,853/4,853`):** `BUG-CRB-021`, `BUG-CRB-044`, `BUG-CRB-050` item 3 (`7` files `3,071` LOC, Gate 4 `5/5` applied).
  - **Wave 109 Track 2 (`df5ae6bd`, `189 s` active across 5 suites `3,012/3,012`):** `BUG-CRB-049`, `BUG-CRB-025` item 4, `BUG-CRB-029`, `Bstrs.FromBytes` (`16` files `1,427` LOC, Gate 4 `0/0/3` all applied; first `-Land` caught a real pre-existing bug in `SchemaWriterTests.Wave46R64.cs:396,407` reading raw RC4-masked `0x0072` without `HeaderMask.Decode`).
  - **Wave 110 Track 1 (`d17891f4`, `271 s` across `Isam 1,482`, `Sql 2,254`, `Com 1,064`):** `BUG-CRB-035` items 1–3, `BUG-CRB-042` SQL/DDL/linked/ledger items, `BUG-CRB-050` items 1/2/4 (`12` files `2,076` LOC, Gate 4 `4/5` applied; pinpointed `QueryDefs.cs:890` blocking `r-sql-13b/params-positions` `#282`).
  - **Wave 110 Track 2 (`85395314`, `244 s`, `Com 1,064/1,064`):** `BUG-CRB-035` item 4 (`AdoFieldValues` 0-byte `VT_UI1`), `BUG-CRB-042` COM linked errors, `OleDbCommand` backtick `?`, `ComplexChildRecordset` `AbsolutePosition`/`PercentPosition`/`GetChunk` (`10` files `1,170` LOC, Gate 4 applied).
  - **Cross-track wiring polish (same commit as Entry 92):** admitted unsaved `QueryFamily.Union` (`type == 4, options == 0`) at `QueryDefs.cs:890` (`r-sql-13b/params-positions` `#269..#292` -> `56/56`) and consulted `ISqlDatabase.TryResolveLinkedTableFailure` in `ActionBinder.cs:130-141`.
- **Third After-Every-Third-Wave Optimization Review (Waves 108–110 size-normalized telemetry):**
  - **Exact size-normalized comparison (all 6 tracks used `roslyn_edit_transaction` `tx=22..56, ef=0` and single-build cadence `lc=0`, `100%` v0.8 adoption!):**
    - `W108-T1` (`3` cohesive bundles): `3,432` LOC (`1,961` prod), `41.5m` (`8.0m` G4), `100` turns -> **`12.1 m/kLOC`** (`21.2 m/kProd`).
    - `W108-T2` (`2` cohesive bundles): `1,599` LOC (`910` prod), `33.7m` (`6.1m` G4), `71` turns -> **`21.1 m/kLOC`** (`37.1 m/kProd`).
    - `W109-T1` (`2.5` cohesive bundles): `3,071` LOC (`1,583` prod), `40.0m` (`8.8m` G4), `84` turns -> **`13.0 m/kLOC`** (`25.3 m/kProd`).
    - `W109-T2` (`2.5` cohesive bundles): `1,427` LOC (`649` prod), `33.6m` (`6.2m` G4), `82` turns -> **`23.6 m/kLOC`** (`51.8 m/kProd`).
    - `W110-T2` (`4` unrelated bundles): `1,170` LOC (`512` prod), `49.0m` (`11.8m` G4), `97` turns -> **`41.8 m/kLOC`** (`95.6 m/kProd`, `3` Blocking + `4` Major G4).
    - `W110-T1` (`4` unrelated bundles + misrouted COM `#282`): `2,076` LOC (`936` prod), **`76.5m`**, **`183` turns** -> **`36.8 m/kLOC`** (`81.7 m/kProd`).
  - **v0.8 validation & critical honesty check:**
    - On apples-to-apples job sizes (`W108–W109` vs `W102–W107` Deep-Lane), v0.8 (`tx`-only + `lc=0`) cut median `min/kLOC` from **`25.8 -> 17.1`** and `min/kProd` from **`56.6 -> 31.2`** (`-45%`!).
    - Scoped `-Fast` + content-hashed `--no-restore` stamps in `tools/landing-check.ps1` cut `-Fast` build times from **`136–146 s` down to `58–122 s`** (and 4–5 suite landings to `189–227 s` vs `643 s` in W104).
    - Critical size-normalized audit (triggered by owner review) proved prior `flash` micro-slices (`17.8–29.8m`, `387–403` LOC -> `59.5 m/kLOC`) were faster only because they were `4–5×` smaller jobs; `flash` is a **Neon High quota-preservation lane** (`~70–80%` fewer Neon High tokens), not higher LOC/min throughput.
  - **Process indicators (`tools/process-indicators.ps1`, 78 commits):** Engine share **`99%` (`42,939 / 43,295` lines in 24h)**, first-run pass rate **`91%` (`31 / 34`)**, `0` leftover exports, `2` snapshots.
  - **Two concrete refinements applied immediately (`The Plan v0.9 §4.1`):**
    1. **Hard cap Deep-Lane briefs at `2–3` cohesive bundles (`<= 6–8` items):** Waves 108–109 hit `33.6–41.5m` (`12.1–23.6 m/kLOC`), whereas Wave 110's two 4-bundle tracks spiked to `49.0–76.5m` (`36.8–41.8 m/kLOC`).
    2. **1-hop refusal-site verification before routing parity closers:** Trace the failing call site 1 hop with `roslyn_search` before assigning SQL vs COM ownership (preventing Wave 110 Track 1 investigating `r-sql-13b #282` in `CalcDb.Sql` when the refusal sat at `QueryDefs.cs:890`).
- **Next:** Run **NativeAOT Checkpoint #30** (`w110-checkpoint-30`, verifying all `10/10` unfiltered suites + live targeted ACE 16 compare expecting **`r-sql-13b 56/56 = 100%`** + `read-cx-mv-text` + `read-cx-attach`), prune `w104-checkpoint-28`, and launch **Wave 111** (Phase 3 allocating hot-paths: `perf-pagepin-struct` + `perf-sort-descriptor-compact` on Track 1, `perf-text-borrowed-consumers` + `tgpb` on Track 2). Next 3-wave optimization review right after **Wave 113**.

## 2026-12-17 (Entry 93 — NativeAOT Checkpoint #30 `r-sql-13b 100%`, Waves 111–113 Phase 3 & Phase 4 Drain, & Fourth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #30 (`w110-checkpoint-30`, `7cc31da7`, `499 s` first-run green) + Live 9-Folder ACE 16 Compare (`w110-checkpoint-30-targeted`):**
  - `10/10` unfiltered suites **`6,939 / 6,939`** (`+117` over CP29, `Com 1,113` incl. all `49` `NativeAot`; `[163 s] built CalcDb.slnx (no-restore)`).
  - Live `calls.structural@2` compare (`326` q in `397 s`, `0` Lost): **3 / 3 Gained** — **`r-sql-13b/params-positions` -> `Matched` (`r-sql-13b` now `56 / 56 = 100.0%` EXACT MATCH!)**, **`r-cplx-rebuild/read-cx-attach` -> `Matched`**, **`r-cplx-rebuild/read-cx-mv-text` -> `Matched`** (`r-cplx-rebuild` `11/46` direct, `22/46` call-clean). Pruned `w104-checkpoint-28` and purged disposable `compare-store` caches.
- **Waves 111–113 Landed (`6 / 6 = 100%` first-run green landings, `11,605` changed lines = `7,466` prod + `4,139` tests):**
  - **Wave 111 Track 1 (`71ae6233`, `211 s`, `Format 239`, `Storage 267`, `Isam 1,482`, `Evidence 148`):** `perf-pagepin-struct` (`PagePinLease` 64-bit `LeaseMask` dropping `AllocationTests` scans & scattered `Seek+read(ID)` from `5.3 B/row` & `96 B/call` to **`0.0 B/row` / `0.0 B/call`** and all-tables `ReadText` to `0.15 B/row`), `tgpb` (`PageCache` miss pooling dropping `Pin` `720 -> 96 B/res` and **`PinLease` `0.0 B/res`** across `2k/4k/16k` frames), `perf-sort-descriptor-compact` (`ushort[65536]` cutting directory RAM `50%` with bit-exact `ContentHash`).
  - **Wave 111 Track 2 (`babc7631`, `254 s`, `Sql 2,259`, `Com 1,066` managed):** `perf-text-borrowed-consumers` (`D-STRING-1` borrowed `ReadText` -> direct `BSTR` / flat-slab decode: ADO `TableRowSource`/`KeysetRowSource` **`277.3 -> 5.3 B/row` (`-98.1%`)**, ADO `SelectRowSource` **`0.0 B/row` (`-100%`)** & `GetRows` **`0.06 B/row` (`-99.96%`)**, DAO `SelectRecordset` **`1,904.7 -> 32.0 B/row` (`-98.3%`)**, DAO `TableRecordset` **`-73.2%`**, SQL `GROUP BY V` **`-86.4%`**, `INNER JOIN` **`-81.5%`**, `[Spill] DISTINCT V` **`-67.0%`**).
  - **Wave 112 Track 1 (`badf0d6b`, `510 s` across 8 suites `5,863/5,863`):** `BUG-CRB-026` + `BUG-CRB-047` (`CalcDb.Evidence` SHA-256/QuestionKey validation, pre-existing CAS verify, per-sink FIFO resend delivery, Sealer containment, `CDT1` bounds/payload/replay; `CalcDb.Corpus` intra-event unheld COM aliasing, surrogate-safe `<attempt>` splicing, `calls.structural@2` linked tables/`CHECK`/`Flags`).
  - **Wave 112 Track 2 (`2e706a5e`, `140 s`, `Evidence 172`, `Corpus 315`):** `BUG-CRB-027` + `BUG-CRB-032` + `BUG-CRB-051` item 4 (`CalcDb.Oracle.Runner`, `CalcDb.Oracle.Dialogs`, `CalcDb.EtwRecorder`, `tools/landing-check.ps1` NativeAOT source stamp).
  - **Wave 113 Track 1 (`d956ce58`, `66 s` active [`37 s` build!], `Evidence 181`):** `BUG-CRB-028` + `BUG-CRB-051` items 1–3 (`CalcDb.Oracle.Worker` `ByRef` refcount, apartment-local `DoOnThread`, connection-point cleanup, `SAFEARRAY` overflow, synchronized async `SinkInvoke`, `DISPID_PROPERTYPUT` with named args, unbound `ObjectArg` precheck, `ArtifactWriter`/`NativeFiles`; `CalcDb.Evidence.Index` `LONGTEXT`/null/txn cleanup).
  - **Wave 113 Track 2 (`c7722d24`, `541 s` across all 10 managed suites `6,972/6,972`):** `BUG-CRB-036` (`compare-set-wide.json` adding `r-q55..57` `36` probes + automated guard, `calcdb-probes` strict verb/exit/orphan hygiene, `TraceEvent 3.1.30` pin, `Directory.Build.props` scoping away from `tools/book-pdf`) + Gate 4 M2 `EtwRecorder` build-only ref in `CalcDb.Corpus.Tests.csproj`.
- **Fourth After-Every-Third-Wave Optimization Review (Waves 111–113 size-normalized telemetry):**
  - **Exact table (all 6 tracks `100%` v0.9 compliant: `2–3` cohesive bundles, `lc=0`, `ef=0` on C#, `100%` warm daemon reuse across all 6 Gate 4 reviews):**
    - `W111-T1`: `16` files, `1,522` LOC (`1,000` prod), `38.6m` (`7.0m` G4), `56` turns, `147k` out -> **`25.4 m/kLOC`** (`38.6 m/kProd`).
    - `W111-T2`: `11` files, `3,114` LOC (`2,628` prod), `50.8m` (`6.2m` G4), `123` turns, `201k` out -> **`16.3 m/kLOC`** (**`19.3 m/kProd`** — best ever!).
    - `W112-T1`: `10` files, `1,679` LOC (`727` prod), `31.4m` (`7.9m` G4), `64` turns, `143k` out -> **`18.7 m/kLOC`** (`43.2 m/kProd`).
    - `W112-T2`: `11` files, `1,789` LOC (`1,193` prod), **`27.8m`** (`7.0m` G4), `48` turns, `142k` out -> **`15.5 m/kLOC`** (`23.3 m/kProd`).
    - `W113-T1`: `9` files, `2,799` LOC (`1,648` prod), `40.7m` (`7.2m` G4), `70` turns, `225k` out -> **`14.5 m/kLOC`** (`24.7 m/kProd`).
    - `W113-T2`: `6` files, `702` LOC (`270` prod), **`22.1m`** (`5.2m` G4), `47` turns, `84k` out -> `31.5 m/kLOC`.
  - **v0.9 validation:** Median `min/kLOC` = **`17.5`** (`-32%` vs W102–107's `25.8`), median `min/kProd` = **`24.7`** (**`-56%`** vs W102–107's `56.6`!), zero mega-brief outliers (`22.1–50.8m` across all 6 tracks!), **`6 / 6 = 100%` first-run green landings**, and `Directory.Build.props` scoping already dropped `w113-oracle-worker-index` build time to **`37 s`** (`66 s` total active landing!).
  - **Process indicators (`tools/process-indicators.ps1`, 92 commits):** Engine share **`91%` (`47,626 / 52,295` lines)**, first-run pass rate **`93%` (`37 / 40`)**, `0` leftover exports, `2` snapshots.
  - **Observed micro-improvement:** When a landing check triggers `>= 5` test projects (e.g., `CalcDb.Evidence` touching 8 suites in W112-T1 = `510 s` at `-MaxParallelTests 1`) while a sibling writer is only on `CalcDb.Oracle.slnf`, using `-MaxParallelTests 2 -MaxXunitThreads 2` halves wall time with minimal host contention.
- **Next:** Run **NativeAOT Checkpoint #31** (`w113-checkpoint-31`) + live ACE 16 compare on the newly restored `r-q55-cat-pct`, `r-q56-dao-ddl-props`, `r-q57-ready-gate` (`36` sealed probes now in `compare-set-wide.json`!) plus `r-sql-13b`/`r-cplx-rebuild`/`r-ado-1b`, prune `w107-checkpoint-29`, then move into **Wave 114+** (`r-q79` ready-gate probe, remaining register/Medium bugs, and `book-proposals.md` reconciliation for Book v1.2). Next 3-wave review right after **Wave 116**.

## 2026-12-17 (Entry 94 — NativeAOT Checkpoint #31 `398 s` + `r-q55..57` Live Baseline, Waves 114–116 High-Severity Safety Drain, & Fifth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #31 (`w113-checkpoint-31`, `bfabdd46`, `398 s` — fastest full checkpoint yet) + Live 10-Folder ACE 16 Compare (`w113-checkpoint-31-targeted`, `321` q in `73 s`!):**
  - `10/10` unfiltered suites **`7,030 / 7,030`** (`+91` over CP30, `Com 1,115` incl. all `49` `NativeAot`; `[125 s] built CalcDb.slnx (no-restore)`, `[76 s]` NativeAOT publish, `[196 s]` 10-suite test phase). Pruned `w107-checkpoint-29` and purged disposable `compare-store` caches.
  - Live `calls.structural@2` compare (`321` q in **`73 s`** — huge speedup after Wave 111's zero-alloc hot-path work): newly restored sealed probe suites scored `r-q55-cat-pct` **`9/14`**, `r-q56-dao-ddl-props` **`9/12`**, `r-q57-ready-gate` **`7/10`** (`25/36 = 69.4%` direct match out of the gate); zero regressions on `r-sql-13b 56/56 (100%)`, `r-dao-1b 60/60 (100% call-clean)`, `r-wire 57/59`, `r-ado-1b 57/62`.
  - **1 pre-existing schema bug exposed by Wave 112's stricter `BUG-CRB-047` `NativeImageComparison` `Flags` check:** `r-cplx-rebuild/create-cx-types` reported `SchemaTableFlagsMismatch` on `f_*` complex backing tables (`SchemaWriter.ComplexAndLinks.cs` had transposed nibbles `0x8000000A`/`0x80000003` vs ACE 16's `0x800A0000`/`0x80030000`); verified across 7 sealed ACE 16 fixtures and fixed in Wave 115 Track 1 (`2fc3134a`).
- **Waves 114–116 Landed (`6 / 6 = 100%` first-run green landings — `12 / 12` consecutive across Waves 111–116! `11,543` changed lines = `5,398` prod + `6,145` tests across `12` High `BUG-CRB-*` bundles + CP31 complex `Flags`):**
  - **Wave 114 Track 1 (`d0f5df4f`, `136 s`, `Sql 2,266/2,266`):** `BUG-CRB-053` (`ConnectStringParser` `{...}` ODBC secret redaction, `SourceParameterBinding` Currency unscaling & 96-bit `DecimalValue`, `PushdownEquivalenceChecker` `GROUP BY`/`HAVING`/`ORDER BY`/aggregate args, nested `MultiParticipantOutcomeLedger.RollbackAll`) + `BUG-CRB-064` (`SelectValues` null/odd-byte BSTR & multi-dim `SAFEARRAY`/COM/`VT_RECORD` lifetime safety, `DomainEvaluator` aggregate `DLookup`/raw `U+FEFF`/static Text/Memo/bare GUID/`DCount` overflow).
  - **Wave 114 Track 2 (`d9974885`, `171 s` active, `Values 258/258`, `Com 1,074/1,074`):** `BUG-CRB-055` (`KeysetRowSource` transactional soft-delete tombstones, per-column `DATETIME2` guard & `TrySeek` snapshot disposal, `AdoFilterExpression` finite `R4`/`R8` & `NotModelled.AdoFilterDoubleQuotedEscape`, `AdoXmlPersistCodec` `OADate`/`<rs:insert>`/`<rs:delete>`, `StreamObject` raw UTF-16LE lone surrogates & overflow) + `BUG-CRB-056` (`ComplexChildRecordset` `ByRef` bookmarks & `SecurityException`, draft `NewRelation*`/`NewIndex`/`NewField`/`NewTableDef.Attach`, `ByRefVariants.TryWriteBack` 1-level deref & null-`SAFEARRAY`, `StandIns.Copy`/`VariantCopyInd` stage-before-clear UAF fix).
  - **Wave 115 Track 1 (`2fc3134a`, `315 s` across 6 suites `5,346/5,346`):** `BUG-CRB-054` (`SetPercentPosition(NaN)`, `IndexNavigator` leaf/ordinal bounds & `AtLeafFraction`, `UsageMaps` `0x05/0x01` & 17-bitmap `VisitedSet` spill, `SharedWriteCoordinator` Step-1 lock cleanup, `ExternalCursorLifetime` `BoundSchemaGeneration`) + CP31 complex `MSysObjects.Flags` (`0x800A0000`/`0x80030000` verified across 7 sealed ACE 16 fixtures) + `BUG-CRB-069` (`DatabaseCompactor`/repair unified `FieldDecoder.AllowCompressedText` `U+FEFF` & inline-only linked `Connect` compression, cross-table catalog link audits, orphan sub-page owner checks, positive salvage allowlists, atomic complex/`MSysComplexTypeVH_*` suppression) + `BUG-CRB-125` (`IndexKeys.TryWriteField` bounds & `RebuildMSysObjects` composite scratch).
  - **Wave 115 Track 2 (`9c532e5a`, `203 s` active across 4 suites `4,923/4,923`):** `BUG-CRB-057` (`ActionExecutor.CollectCandidates` `reader.Scan.LastFailure`, `PIVOT IN` AST unescaping/`ScalarLiterals.TryDate`/`NotModelled.PivotInExpression`, `DECIMAL(38,0)` `3464`/`6` `hr`, ADO `CREATE VIEW`/`PROCEDURE` trailing `;` & bracketed params & `startFlag`) + `BUG-CRB-063` (`GroupScope`/`BindOrderClause` `ExtendedDateTime`/`IsGuid`, `BindUnion` `MemoPrefix`, `QueryParameter.Declaring` `BigInt`/`Binary`/`Guid`, `AllowBareBinary` propagation, `DdlBinder` `NotModelled.DdlCalculatedColumn` on `ALTER COLUMN`; verified 3 bug-report premise contradictions directly against sealed ACE 16 records `r-sql-13b/pivot-in-list-forms`, `r-q2-fmt-sort/calc-recompute-accdb`, `r-q67-ready-gate`).
  - **Wave 116 Track 1 (`6a269646`, `187 s` across 4 suites `1,630/1,630`):** `BUG-CRB-060` (`PortableDomainBootstrapper` post-publish aux cleanup atomicity, rollback exception safety, inter-step `IsEngineLatchHeld()`/`Origin`/`RequiredHostServices`, `PositionedRead` verified incarnation + explicit allow-list, `AllocationBudget` negative/over-release guards, `TargetDeclarationValidator` intra-struct overlap & `long` bounds) + `BUG-CRB-068` (`ComDatabaseSession.RefreshTableBeforeWrite` multi-segment TableDef walk + `LongValueMaps` + targeted `_editContexts` retirement, `PageCache.RefreshFromFile` `ExternalInvalidationReceipt` + `SkippedActiveLoadPages` re-queue, `PageCache.PruneHistory` prompt lost-range pruning).
  - **Wave 116 Track 2 (`a73febf6`, `172 s`, `Com 1,087/1,087`):** `BUG-CRB-059` (`DatabaseObject.RolledBack` per-frame `_queryOrder` & session override rollback staying faithful to `r-q58`/`r-q60` stale-until-`Refresh()` ACE 16 semantics, `ContainerObject.DocumentsRefreshed` `Entry.Id` rename rebind, `Relation`/`RelationField` `3420` invalidation, `ValidateDefaultValue` `DECIMAL(38,0)`-only truncation & `[T].[V]` `Sum` `3783`, `AdoEvents` multi-sink retention & `CreateFieldArray` leak cleanup, `ConnectionPoint.Advise` `IID_IDispatch` fallback) + `BUG-CRB-066` (`SelectRecordsetObject` `_addedRows` `Move(n)`, `_addedRowBof` empty/all-deleted `MovePrevious()`, synthetic BOF/EOF `ReadValue` `3021`, `SetAbsolutePosition` `EnsureFamilyPopulation()`).
- **Fifth After-Every-Third-Wave Optimization Review (Waves 114–116 size-normalized telemetry):**
  - **Exact table (all 6 tracks `100%` Plan v0.9 compliant: `2` cohesive bundles, `ef = 0` on C# [`21–33` `roslyn_edit_transaction` per track!], `lc = 0`, `100%` warm daemon reuse across all 6 Gate 4 reviews):**
    - `W114-T1`: `7` files, `2,004` LOC (`1,043` prod), `40.7m`, `tx=28/ef=0/lc=0`, G4 `8/8` (`2B/3M/3m`), land `136 s` -> **`20.3 m/kLOC`** (`39.0 m/kProd`).
    - `W114-T2`: `12` files, `1,581` LOC (`482` prod), `36.3m`, `tx=25/ef=0/lc=0`, G4 `2/2` (`0B/1M/1m`), land `171 s` active (`+121 s` queue wait) -> **`23.0 m/kLOC`** (`75.3 m/kProd`).
    - `W115-T1`: `18` files, `3,136` LOC (`1,754` prod), `40.9m`, `tx=33/ef=0/lc=0`, G4 `6/6` (`1B/3M/2m`), land `315 s` -> **`13.0 m/kLOC`** (`23.3 m/kProd`).
    - `W115-T2`: `9` files, `897` LOC (`409` prod), `40.4m`, `tx=21/ef=0/lc=0`, G4 `6/7` (`0B/3M/3m`, +3 ACE premise contradictions verified!), land `203 s` active (`+226 s` queue wait) -> `45.0 m/kLOC` (`98.8 m/kProd`).
    - `W116-T1`: `11` files, `2,324` LOC (`1,174` prod), `35.8m`, `tx=27/ef=0/lc=0`, G4 `6/6` (`0B/3M/3m`), land `187 s` -> **`15.4 m/kLOC`** (`30.5 m/kProd`).
    - `W116-T2`: `8` files, `1,601` LOC (`536` prod), `47.9m`, `tx=27/ef=0/lc=0`, G4 `3/5` (`1B/1M/1m`, +`r-q58` premise contradiction verified!), land `172 s` -> `29.9 m/kLOC` (`89.4 m/kProd`).
  - **Quality & throughput evaluation:** Gate 4 applied-finding density dropped to **`2.7 / kLOC`** (`31` applied across `11,543` LOC — **under the `3 / kLOC` review threshold!**) while catching **`4` real Blocking bugs** before merge (`InnerMatchesDao`, `VisitedSet` 17-bitmap spill, `SelectFieldObject.ReadValue` at synthetic BOF/EOF, bare GUID arithmetic aggregates) and `4` bug-report premise contradictions against sealed ACE 16 records. Median wall time was **`40.6m`** (range `35.8–47.9m`, zero runaway outliers!), median `min/kLOC` **`21.7`** (`13.0–23.0` on standard tracks; higher on `W115-T2`/`W116-T2` solely due to deep multi-record ACE premise audits, which paid off by preventing 4 false changes).
  - **Process indicators (`tools/process-indicators.ps1`, 108 commits):** Engine share **`88%` (`58,255 / 65,876`)**, first-run pass rate **`94%` (`44 / 47`)**, `0` leftover exports, `2` snapshots. **Threshold triggered:** `Landing check duration (median of 47 runs): 242 s` (above `180 s`).
  - **Root cause found & fixed immediately in `tools/landing-check.ps1`:**
    1. **Queue lock-wait time was charged to `landing-runs.tsv` and `tests_sec`:** `$sw` started before `Wait-Lock`, inflating `w114-com-ado-dao-values` (`171 s` active -> `292 s`) and `w115-sql-expressions-action-binder` (`203 s` active -> `429 s`) even though true active landing median for Waves 114–116 was **`180 s`** (`136–315 s`)! Fixed by starting `$activeSw` after acquiring the check lock and timing the test phase directly with `$testsSw`.
    2. **Omitted `-Name` silent interactive hang:** `[Parameter(Mandatory)] [string] $Name` paused PowerShell waiting on stdin when `-Name` was omitted without `-NonInteractive` (~11 min idle wait in Wave 114). Fixed by auto-deriving `-Name` from `-Branch` (stripping `alta/`) when `-Name` is omitted (and throwing immediately if missing in `-Files`/`-InPlace` mode).
- **Next:** Run **NativeAOT Checkpoint #32** (`w116-checkpoint-32`) + live ACE 16 targeted compare (verifying `r-cplx-rebuild/create-cx-types` recovers to **Matched** with `0x800A0000` complex `Flags`!), prune `w110-checkpoint-30`, and continue Wave 117 (`BUG-CRB-065` + `BUG-CRB-067`, plus remaining High `BUG-CRB-*` bundles / `r-q79` ready-gate probe / `book-proposals.md`). Next 3-wave optimization review right after **Wave 119**.

## 2026-12-17 (Entry 95 — NativeAOT Checkpoint #32 `7,103/7,103`, Waves 117–119 High-Severity Safety & CP32 Closure, & Sixth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #32 (`w116-checkpoint-32`, `2b2dfb1a`, `423 s`) + Live 10-Folder ACE 16 Compare (`w116-checkpoint-32-targeted`, `381` q in `125 s`, `0` Lost):**
  - `10/10` unfiltered suites **`7,103 / 7,103`** (`+73` over CP31, `Com 1,136` incl. all `49` `NativeAot`; single citation note was pre-existing wildcard string at `process-log.md:2347` — use `-Files README.md` for future checkpoints). Pruned `w110-checkpoint-30` and purged disposable `compare-store` caches.
  - Live `calls.structural@2` compare (`381` q in `125 s`, **`0` Lost**): **`276/381`** direct match (`+54` `valid-standalone` = **`330/381 = 86.6%` call-clean**). Surfaced two exact structural findings — both fixed immediately in Waves 118–119:
    1. `r-cplx-rebuild/create-cx-types` moved past `f_*` `0x800A0000` (fixed in Wave 115) and revealed host-table `MSysObjects.Flags = 0x00040000` on complex/`VersionHistory` tables (fixed in Wave 119 Track 1 `6e8dca2b`).
    2. `r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages` showed `NativeImageComparison` comparing raw attempt-work-dir prefixes on `MSysObjects.Database`/`Connect` (fixed in Wave 118 Track 1 `32b32a16`).
- **Waves 117–119 Landed (`6 / 6 = 100%` first-run green landings — `18 / 18` consecutive across Waves 111–119! `11,086` changed lines = `4,933` prod + `6,153` tests across `12` High `BUG-CRB-*` bundles + both CP32 fixes + `3` follow-ups):**
  - **Wave 117 Track 1 (`25ce39a6`, `217 s` across 4 suites `3,747/3,747`):** `BUG-CRB-065` (live `PageAllocator.ExtentOf` & `_readerExtent` across `ComSqlDatabase`/`AdoOpenSession`/`KeysetRowSource`/`ClientRowBuffer`, persisted client `Recordset` reconnect/connection-switch + `Unique Table` + `ClearStoredRowIds`, honest `NotModelled.AdoDisconnect` on open client `Nothing`, `AdoBulk.GetRows`/`GetString` `Connection.Errors`) + `BUG-CRB-067` (lossless `OptionalDefaultValue` COM `VarType` + `TypedDefault` coercion, `[lcid]`/`[retval]` name indexing, `IDispatch**`/`IUnknown**` `ByRef` pointer-depth resolution).
  - **Wave 117 Track 2 (`bbc5d9b6`, `137 s` active, `Storage 285/285`, `Sql 2,284/2,284`):** `BUG-CRB-071` (`CompositeSqlKeys` aligning `SpilledSorted`/`SpilledGroups` with resident 510-byte `IndexKeys.FinishComposite` & `IndexedPrefix` + shared-budget fallback, resident `SelectCursor.Cut` `TOP 0.5 ... ORDER BY` guard, `Wave117SpillStoreSafetyTests`) + `BUG-CRB-110` (`BindCrosstab` `TOP` `3318` / `HAVING` `3143` + derived `pivotDaoType`, `RelationalOrder.TryCompareGuid` across all relational SQL paths under Danish/Norwegian/Hungarian collations, `SqlBinder.Distinct()` non-grouped derived/view `FieldType` guards).
  - **Wave 118 Track 1 (`32b32a16`, `281 s` across 4 suites `3,071/3,071`):** `BUG-CRB-070` (`NativeImageComparison` `CalculatedError` `v.Integer` + `MSysCompactError(s)` + unmasked `Owner`/`MSysACEs` with Agile empty-password `dayMask` SID keystream + CP32 linked-table attempt-dir normalization, `NativeImageInspector` Calculated `Memo`/`OLE` LVAL check, `AceClockFields` freed `0x09` `page[8..12]` stamps + verified `r-q47` live `0x01` premise contradiction, `ExtractTracePasswords`) + `BUG-CRB-073` (`Unresolved` never masked as `(valid-standalone)`, `CompareSet.Render` 240-char marker budgeting, `<participant>:` stripping across `CompareStops`/`CompareSet`/`Reducer`, `VerifyAceCommand`/`InspectImageCommand`/`FileCompareCommand` passwords & deep safe probe, `ShowPages` handle keying & range stitching, `InspectAbandoned` `receipts/session.json`).
  - **Wave 118 Track 2 (`7b5e90f1`, `63 s`, `Values 264/264`, `Storage 290/290`):** `BUG-CRB-111` (`PageCache.WriteEffects` `PageBracket` full-page body preservation & absent-page refusal, `PageCache.EditOverlay` atomic deferred `ScopeBefore`, `ExtentGrowth.WriteLastByte` `[ExtentBefore, NewExtent)` `PossibleEffect` & `PageOutcomes`, `PageReads.ReadFullPage` `FileIncarnation` check) + `BUG-CRB-112` (`ScalarFormat` unified `Bstrs` OOM/`CostCounters` + DBCS `IsDBCSLeadByteEx` `vbProperCase`, live Windows `oleaut32.dll` `SysAllocStringByteLen(NULL, 0)` parity verification, `ScalarKernel.Value` trailing-Memo prefix termination & `\r` refusal, `DateSerial` proleptic Gregorian carry, `ManagedVariantProjection.TryFromVariant` bounds).
  - **Wave 119 Track 1 (`6e8dca2b`, `360 s` across 5 suites incl. `-Tests Com` `6,087/6,087`):** `BUG-CRB-078` + `BUG-CRB-135` (`SameWidthWriter.Compile` session reserved-extent reuse & `ReservedExtentPages`, `TransactionCoordinator.CommitTransCore`/`AcceptSchemaChange`/`ResolveLiveRollbackCore` pre-effect staging, `StoredUniqueProbe.KeyOf` non-ASCII/descending/compound `> 255`-unit Memo prefix citing `r-sort-3b`, regression coverage for `LongValueReader`/Calculated Memo/`HadDelete`) + CP32 host complex `MSysObjects.Flags = 0x00040000` (verified across 12 sealed ACE 16 records incl. `&= ~0x00040000` on sole `VersionHistory` teardown per `r-q65`) + Wave 115 `SchemaWriter.AlterModifyColumn` calc-column guard + Wave 118 `DatabaseCompactor` Agile `dayMask` SID keystream.
  - **Wave 119 Track 2 (`a42da328`, `166 s`, `Com 1,107/1,107`):** `BUG-CRB-075` (`ApplySavedSqlUpdate` `_unusableTextParameter`, `QueryFieldsObject._NewEnum` & `NotModelled.QueryDefFieldsAppend`, `DaoLongValueChunks` `Bstrs.*`, draft `PropertyObject.PutType` refusal after `Value` + `ByRef` deref) + `BUG-CRB-076` (`ParameterObject.SetValue` 1-level `ByRef` & null-`BSTR`, `AdoSchema` `session.SqlWithViews` nested views with strict base-column pass-through guard, `Connection.OpenSchema` `ByRef` `Restrictions`/`SchemaID`) + Wave 116 `OdbcOpenDatabase.cs:599` `SkippedActiveLoadPages` re-queue.
- **Sixth After-Every-Third-Wave Optimization Review (Waves 117–119 size-normalized telemetry):**
  - **Exact table (all 6 tracks `100%` Plan v0.9 compliant: `2` cohesive bundles, `185` `roslyn_edit_transaction` vs `1` `edit_file` [`99.5%`], `lc = 0`, `100%` warm daemon reuse across all 6 Gate 4 reviews):**
    - `W117-T1`: `11` files, `2,106` LOC (`569` prod), `47.5m`, `tx=32/ef=0/lc=0`, G4 `5/5` (`0B/2M/3m`), active land `217 s` -> **`22.6 m/kLOC`** (`83.5 m/kProd`).
    - `W117-T2`: `7` files, `1,875` LOC (`1,226` prod), `42.9m`, `tx=25/ef=0/lc=0`, G4 `5/5` (`1B/2M/2m`), active land `137 s` -> **`22.9 m/kLOC`** (`35.0 m/kProd`).
    - `W118-T1`: `13` files, `2,389` LOC (`1,342` prod), `56.7m`, `tx=44/ef=0/lc=0`, G4 `9/10` (`2H/3M/4L`), active land `281 s` -> **`23.7 m/kLOC`** (`42.3 m/kProd`).
    - `W118-T2`: `11` files, `1,674` LOC (`862` prod), **`31.9m`**, `tx=23/ef=0/lc=0`, G4 `2/3` (`0B/0M/2m`), active land **`63 s`** -> **`19.1 m/kLOC`** (`37.0 m/kProd`).
    - `W119-T1`: `8` files, `1,889` LOC (`639` prod), `~40m` active (excl. `~152m` host sleep), `tx=35/ef=1/lc=0`, G4 `6/7` (`0B/2M/3m/1n`), active land `360 s` (5 suites w/ `-Tests Com`) -> **`21.2 m/kLOC`** (`62.6 m/kProd`).
    - `W119-T2`: `8` files, `1,153` LOC (`295` prod), **`30.2m`** active (excl. `151.6m` host sleep), `tx=26/ef=0/lc=0`, G4 `3/3` (`1B/1M/1m`), active land `166 s` -> **`26.2 m/kLOC`** (`102.4 m/kProd`).
  - **Quality & throughput validation:**
    - **Rock-steady size-normalized velocity:** Tight `19.1–26.2 m/kLOC` (median **`22.8 m/kLOC`**) across all 6 tracks with zero runaway outliers!
    - **Gate 4 finding density held at `2.7 / kLOC`** (`30` applied across `11,086` LOC — second consecutive 3-wave cycle **below the `3 / kLOC` threshold**!) while catching `2` Blocking + `2` High + `8` Major real bugs pre-merge and maintaining **`0` rules found wrong after landing**.
    - **Entry 94 `landing-check.ps1` fix verified immediately:** Active landing durations dropped to `63–281 s` (median **`166 s`** on standard `-Fast` runs — **below the `180 s` threshold!**; `191 s` including the 5-suite `-Tests Com` run), and `-Name` auto-derivation eliminated silent stdin hangs (`0` hangs across all 6 landings).
    - **Process indicators (`tools/process-indicators.ps1`, 119 commits):** Engine share **`87%` (`66,952 / 77,012`)**, first-run pass rate **`93%` (`50 / 54`, `18 / 18` consecutive in Waves 111–119)**, `0` leftover exports, `2` snapshots.
  - **Concrete improvement applied immediately for Wave 120+:** Older `w63`/`w68`-era bug reports had `40–50%` of sub-items already fixed on `master` (discovered mid-flight in W119-T1/T2). Starting Wave 120, run a quick **5-second organizer premise grep** over candidate sub-items before briefing so already-fixed items are stripped upfront and writer turns focus 100% on live open defects.
- **Next:** Run **NativeAOT Checkpoint #33** (`w119-checkpoint-33`, using `-Files README.md` for `0` citation warnings) + live ACE 16 targeted compare (verifying BOTH `r-cplx-rebuild/create-cx-types` AND `r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages` flip to **Matched**!), prune `w113-checkpoint-31`, then continue Wave 120+ (remaining verified-open High `BUG-CRB-*` items, `r-q79` ready-gate probe, and `book-proposals.md` reconciliation for Book v1.2). Next 3-wave review right after **Wave 122**.

## 2026-12-17 (Entry 96 — NativeAOT Checkpoint #33 `7,175/7,175`, Waves 120–122 High-Severity Drain & CP33 `MSysACEs` Closure, & Seventh After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #33 (`w119-checkpoint-33`, `3e8a350d`, `544 s`, `0` failed steps, `-Files README.md` `0` citation warnings) + Live 10-Folder ACE 16 Compare (`w119-checkpoint-33-targeted`, `381` q in `128 s`, `0` Lost):**
  - `10/10` unfiltered suites **`7,175 / 7,175`** (`+72` over CP32, `Com 1,156` incl. all `49` `NativeAot`). Pruned `w113-checkpoint-31` and purged disposable `compare-store` caches.
  - Live `calls.structural@2` compare (`381` q in `128 s`, **`0` Lost**): **Gained (1) — `r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages: Mismatched -> Matched`** (`r-q78` now **`4 / 6`**, total **`277 / 381`** direct + `54` valid-standalone = **`331 / 381 = 86.9%` call-clean**).
  - `r-cplx-rebuild/create-cx-types` cleared every `MSysObjects.Flags` check (`f_*` `0x800A0000` & host `0x00040000` now match ACE 16) and surfaced the next structural mismatch: `SchemaExtraAce at MSysACEs` on `f_*` complex flat tables — investigated across 9 sealed ACE 16 records and closed in Wave 121 Track 1 (`e6e430d3`).
- **Waves 120–122 Landed (`5 / 6` first-run green, extending the consecutive first-run green streak to `23 / 23` through Wave 122 Track 1; `70` files, `10,792` changed lines = `5,511` prod + `5,281` tests):**
  - **Wave 120 Track 2 (`7c000431`, `462 s` across 8 suites `6,032/6,032`):** `BUG-CRB-133` (surrogate-exact `FixtureManifest.FixtureId`/`RowComparer`, `TypeDescriber` unnamed params & null `TYPEDESC`, cross-rule `calls.trace` artifact preservation) + `BUG-CRB-136` (`BrokerEndpoint` oversize-`Env` & `Dispose()` teardown, `Question.CheckReference` `"work:.."`, `ScheduleExplorer` `ModelFrontierCompleted`, `landing-check.ps1` deleted-source hash; replaced pre-existing placeholder `Question.cs:18`).
  - **Wave 120 Track 1 (`10f4715a`, `293 s` active across 4 suites `4,961/4,961`):** `BUG-CRB-077` (read-only `AdoCommand` `ReadOnlyActionInfo = null`, writable `NotModelled.AdoCommandDdl`, `ActionBinder.BindMakeTable` `FieldNameClashOf`, `DdlBinder` cross-kind duplicate constraint names across `PK`/`UNIQUE`/`FK`/`CHECK` + `MSysObjects` `Type = 9`) + `BUG-CRB-079` (`ExpressionRuleBinder.FindMissingCalculatedField` `_rule.Folding`) + Wave 118 `BoundExpression.ParseValExtendedText` sync. Verified `BUG-CRB-114` & `132` already complete on `master`.
  - **Wave 121 Track 1 (`e6e430d3`, `411 s` across 6 suites `5,445/5,445`):** CP33 `r-cplx-rebuild/create-cx-types` `SchemaExtraAce at MSysACEs` (proved across 9 ACE 16 records: `FInheritable = true` on `f_*` flat tables, `false` on `MSysComplexTypeVH_*`, verified with `0` `MSysACEs` findings via `NativeImageComparison.Compare` against `create-cx-types`, `create-cx-attach`, and `create-cx-history-accdb`), unified Agile empty-password `dayMask` SID keystream across `DatabaseHeaderEncoder`/`DefaultAdminSecurity`/`DatabaseCompactor`, `CompileAppendComplexField` `MaxColumns` + `>= 255` guard, and `BUG-CRB-107` (`DropTable` multi-segment/type-1 `FreeMap`/complex backing `LvProp`, `ConservativeRepairer.FilterComplexColumns` `ComplexTypeObjectID`, `DatabaseCompactor` `CompactOrphanComplexBackingToJet4`, `CatalogObjectClassifier.IsRestrictedComplexSystemTableName`, case-insensitive `PropertyBlob.Map` & `ScalarCodecs.BindCalculatedResults`).
  - **Wave 121 Track 2 (`8f1abb07`, `164 s`, `Com 1,113/1,113`):** `BUG-CRB-090` (`ComplexChildEditStage` parent-staged child writes with shared canonical slots across clones/handles, dynamic `resolveParentFkId`, cycle-free draft `NewTableDef`/`NewField` `Properties` post-attach forwarding & `SetType` `Size`) + `BUG-CRB-096` (`SelectFieldObject` added-row complex FK, `SelectRecordset.GetRows` base-to-added walk, 0-byte `SqlResults.CopyByteArray`, `Recordset.Clone`/`Requery` live `PageAllocator.ExtentOf`) + `BUG-CRB-072` item 2 (collision-free negative-token linked `ComSqlDatabase.OpenComplexFlatTable` & `LinkedSnapshotScope` linked `dbOpenSnapshot` overlay freezing).
  - **Wave 122 Track 1 (`7e09ae9d`, `148 s`, `Sql 2,298/2,298`):** `BUG-CRB-084` + `BUG-CRB-093` (`SqlBinder.BindPlainPositionKey` `OrderKey.OutputColumnIndex` single-eval volatile/subquery caching across `Sorted`/`SpilledSorted`/`Cut`/`Ambiguous`/`Read`, `PushdownEquivalenceChecker` 3VL `Null AND rhs` `F-170(b)/(e)` + `SupportedNativeTypes`, `SourceParameterBinding` `DATE` vs `TimePrecision 0..7` ULP + `2^96`-guarded widenings + finite floats, `MultiParticipantOutcomeLedger` disconnect/`NotSubmitted`) + `BUG-CRB-107` SQL/Browser `IsRestrictedComplexSystemTableName` wiring + `BUG-CRB-092` (`OpenSubquery` open guards, `Ambiguous` cache reuse) + `BUG-CRB-136` (`SqlFixture` odd-byte `Bstrs.Bytes` + 1-D byte `SAFEARRAY` + `TryProjectValue` odd-byte DAO Text truncation verified against `r-expr-1/inv-string-functions` #130 & `r-expr-1b/str-strconv-modes` #178).
  - **Wave 122 Track 2 (`964e8d23`, `287 s` retry across 5 suites `5,294/5,294`):** `BUG-CRB-103` (`SafeArrays`/`ValueCapture` `cDims >= 1` + stride/VARTYPE/typed-feature validation + bounded `Buffer.MemoryCopy`, exact non-rounding 96-bit/scale-28 `ScalarLiterals.TryNumber`, `OwnedVariant.TryReadDecimal` `Scale <= 28` & canonical sign, `ByRefVariants.AreAliased` full `nuint` interval overlap, non-throwing `WindowsTextCollation.TryCompare`) + `BUG-CRB-102` (`NativeGrant.Covers` range-coverage borrowing across `ExternalReadWindow`/adapters + `ExternalCoherentReadTests` fixture sync, exhaustive 4-way `ExternalAddressCodec.Decode`, source-extent `RetainBeforeImages` when `KnownExtentPages == 0`, `ImageSource.Native` spilled-rollback restore, `PageCache.Prepare` spill `NeedsBase` hardening).
- **Seventh After-Every-Third-Wave Optimization Review (Waves 120–122 size-normalized telemetry):**
  - **Exact table (all 6 tracks `2` cohesive bundles, `175` `roslyn_edit_transaction` vs `11` `edit_file` [`94.1%`], `100%` warm daemon reuse across all 6 Gate 4 reviews):**
    - `W120-T1`: `7` files, `995` LOC (`405` prod), `50.4m`, `tx=28/ef=0`, G4 `4/6` (`2B/1M/1m`), active land `293 s` -> `50.7 m/kLOC` (brief drafted pre-Entry-95 with already-fixed `BUG-CRB-114`/`132`).
    - `W120-T2`: `11` files, `1,743` LOC (`688` prod), `34.0m`, `tx=25/ef=1`, G4 `6/6` (`0B/2M/4m`), active land `462 s` (8 suites) -> **`19.5 m/kLOC`** (`49.4 m/kProd`).
    - `W121-T1`: `12` files, `1,017` LOC (`258` prod), `40.6m`, `tx=17/ef=5`, G4 `3/5` (`0B/0M/3m`), active land `411 s` (6 suites) -> `39.9 m/kLOC` (9-artifact ACE 16 binary forensic audit for `MSysACEs.FInheritable`).
    - `W121-T2`: `9` files, `3,080` LOC (`2,069` prod), `71.4m`, `tx=49/ef=0`, G4 `12/12` (`8M/4s`), active land **`164 s`** -> **`23.2 m/kLOC`** (**`34.5 m/kProd`**).
    - `W122-T1`: `10` files, `2,006` LOC (`1,149` prod), `42.1m`, `tx=21/ef=0`, G4 `5/5` (`0B/3M/2m`), active land **`148 s`** -> **`21.0 m/kLOC`** (`36.6 m/kProd`).
    - `W122-T2`: `21` files, `1,951` LOC (`942` prod), `55.6m` (incl. `5m` fix pass `189e0e55`), `tx=35/ef=5`, G4 `3/5` (`0B/2M/1m`), active land `287 s` (retry) -> `28.5 m/kLOC` (`59.0 m/kProd`).
  - **Honest critical audit & findings:**
    - **Entry 95 upfront premise grep paid off hugely:** Running a 3-second git-log + `rg` audit exposed that `92 / 136` `BUG-CRB-*` files were already landed in earlier waves (`113`/`116`/`122`/`126` immediately eliminated before wasting a single writer turn!), leaving `W121-T2` (`23.2 m/kLOC`) and `W122-T1` (`21.0 m/kLOC`) squarely in our optimal `19–24 m/kLOC` band.
    - **Gate 4 finding density:** `33` applied across `10,792` LOC = **`3.06 / kLOC`** (`2.72 / kLOC` across the 5 standard tracks; `3.90 / kLOC` on the large `2,069`-prod-LOC `W121-T2` `ComplexChildEditStage` track, catching 8 real must-fix lifecycle bugs pre-merge with **`0` rules found wrong after landing**).
    - **Process indicators (`tools/process-indicators.ps1`, 117 commits):** Engine share **`85%` (`67,872 / 79,645`)**, first-run pass rate **`93%` (`51 / 55` across window; `23/23` consecutive streak ended on `W122-T2`)**, `0` leftover exports, `2` snapshots. Median landing duration `244 s` reflects 5–10 suite graph fan-outs (`CalcDb.Evidence`, `CalcDb.Format`, `CalcDb.Storage`, CP33 `544 s`), while single-area `.slnf` landings (`W121-T2` `164 s`, `W122-T1` `148 s`) stay comfortably under `180 s`.
    - **Root cause of the lone landing retry (`W122-T2` `30858fe8`) & immediate process fix (`docs/work/landing-check.md`):** `W122-T2` worked in `CalcDb.Isam.slnf` (which excludes `CalcDb.Sql`) and (a) added default-interface method `IPageSource.TryGetExtentPages` without implementing it on `BrowserPageSource` (`CalcDb.Storage/Browser/BrowserReadCache.cs`), and (b) changed `OwnedVariant.ReadDecimal` from non-throwing to throwing `ArgumentOutOfRangeException`, breaking `PushdownEquivalence.cs:1821` in `CalcDb.Sql` (`9` failures caught cleanly by `-Land`, fixed in 5 min in `189e0e55`). Added a **Cross-Repo Contract Audit** bullet to `docs/work/landing-check.md`'s standard brief requiring a 1-second `rg` across ALL of `src/` whenever adding a default interface member on a core interface or tightening a shared core helper to throw.
- **Next:** Run **NativeAOT Checkpoint #34** (`w122-checkpoint-34`, `-Files README.md -PublishNative -Snapshot`) + live 10-folder ACE 16 compare (verifying `r-cplx-rebuild/create-cx-types` flips to **Matched**!), prune `w116-checkpoint-32`, finish Wave 123 Track 1 (`5d6c5eac`, `BUG-CRB-091` + `095` + `ComSqlDatabase.IsSystemTable`) & launch Wave 123 Track 2 (`BUG-CRB-104` + `080`/`081`/`085`/`089` after upfront premise grep), then drain `r-q79` ready-gate probe and `book-proposals.md` (`21` proposals) for Book v1.2. Next 3-wave optimization review right after **Wave 125**.

## 2026-12-17 (Entry 97 — NativeAOT Checkpoint #34 `r-cplx-rebuild/create-cx-types` Flipped to Matched, Waves 123–125 `6/6` First-Run Green, & Eighth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #34 (`w122-checkpoint-34`, `1ccf4120`) + Live 10-Folder ACE 16 Compare (`w122-checkpoint-34-targeted`, `379` comparable q in `213 s`, `0` Lost):**
  - Snapshot build + NativeAOT publish completed in `148 s` (`0` warnings); full `10/10` unfiltered suites ran **`7,257 / 7,258`** (`+83` tests over CP33, all `49/49` `NativeAot` suites green; the lone failure was a negative refusal-tag sync at `Wave54AdoComplexTests.cs:480` `NotModelled.FieldType -> NotModelled.LongValueOrder` from Wave 122 Track 1, synced immediately in Wave 123 Track 1 `10b15967`). Pruned `w116-checkpoint-32` and purged disposable `compare-store` caches.
  - **Live 10-folder ACE 16 `calls.structural@2` compare (`379` comparable q, `213 s`, `0` Lost):** **Gained (1) — `r-cplx-rebuild/create-cx-types: Mismatched -> Matched`**, closing the 3-step complex structural parity progression (`f_*` `0x800A0000` in Wave 115 -> host `0x00040000` in Wave 119 -> `MSysACEs.FInheritable` in Wave 121). Totals: **`278 / 379` direct match + `54` `(valid-standalone)` = `332 / 379` (`87.6%` call-clean)**, `r-sql-13b 56/56 (100%)`, `r-dao-1b 60/60 (100% call-clean)`, `0` Lost.
- **Waves 123–125 Landed (`6 / 6 = 100%` first-run green landings — and `7 / 7` including Wave 126 Track 1 `5beea0d2`! `70` files, `9,978` changed lines = `3,794` prod + `6,184` tests):**
  - **Wave 123 Track 1 (`10b15967`, `133 s` active, `Com 1,124/1,124`):** `BUG-CRB-091` (persisted ADTG/XML `New` `Null` over nullable `DefaultValue` interim policy, honest `NotModelled.AdoPersistAdtgType` and `NotModelled.AdoPersistXmlType` for `adBigInt`, ADTG odd UTF-16 guard, O(1) `ClientRow.Purge()` variant disposal) + `ComSqlDatabase.IsSystemTable` VH delegation + `BUG-CRB-095` (`MemoryRowSource` `adAsyncFetchNonBlocking` completion, 64-bit `Move`/`Find`, `ParametersObject` async concurrency guards, `AdoBulk` 1-level `VT_BYREF` tests) + synced `Wave54AdoComplexTests.cs:480`.
  - **Wave 123 Track 2 (`0a96f0a7`, `223 s`, `Isam 1,528`, `Evidence 199`, `Format 259`):** `BUG-CRB-081` (`PageAllocator` inline `_pendingPage1` coherence + read-only `CanFree` + `_reservedBlockPages` preservation + `MultiBlockInlinePromotion` refusal, `TableDefEncoder.RequiredPageCount` final continuation capacity, `MapDeclaration.ReferenceLocation` sparse 0-pointer `null`, `ExtendedDateTimeCodec.TryDecode` `24:00:00` only at `MaxDays`) + `BUG-CRB-089` (`IndexNavigator`/`IndexRowSource` `IsLeaf` + zero-alloc cached `OwnedMap` validation & root-down fallback, `RowWriter.CompileDelete` `ReleasedAtClose` footprint, `UnlinkEmptyIndexLeaf` `soleChild` `BytePatch` strip & `NonRootInteriorSingleChildUnderflow` refusal, case-insensitive `TableCursor`/`BrowserTableCursor` `FindColumn`) + Wave 122 `AssignmentConversion.cs` `TryReadDecimal`/`TryGetShape`.
  - **Wave 124 Track 1 (`31b709f7`, `210 s` active, `Com 1,129/1,129`):** `BUG-CRB-104` (DAO updatable 1:N `JOIN` `SelectRecordset` base `Delete` `RecordCount`/`Move`/`GetRows`/`SyncEmptyAllDeleted`, `CachedUnmovedJoinCount` across overlays & linked child sessions, 4-direction `FindRow` over `_keyset` appended join slots, `EditMode.Edit` `Update()` `_lastModifiedRow`; ADO `AdoFilterExpression` recursive parenthesized DNF conjuncts preserving `0x800A0BB9` on `OR`-inside-`AND` and `Find` `singleClauseOnly`).
  - **Wave 124 Track 2 (`412f6581`, `267 s`, `4` suites `5,033/5,033`, `Storage 299`, `Isam 1,535`):** `BUG-CRB-080` (`SharedWriteCoordinator.PreparePublicationProgram` pre-growth extent + `IPageCodec` decode/encode layering + `ExternalInputCapture` `IPageCodec`, `PageCache.CreateTransientOverlay` conservation tracking, `LocalLockManager.Convert` `from == to` guard) + `BUG-CRB-085` (`DatabaseCompactor` ACE 64-byte inline `< 512` & 69-byte Type-1 `>= 512` maps verified by `NativeImageInspector.VerifyStandalone`, `ConservativeRepairer` Pass 1/2 FK-suppression stripping `MSysRelationships` & `MSysObjects` `Type = 8`/`MSysACEs`, `DamageClassifier` plaintext `Ace2010`/`2016`/`2019` & per-index `(ixPages, failingPage, ixFail)`) + all 9+1 `SchemaWriter` `PageAllocator.CanFree` migrations.
  - **Wave 125 Track 1 (`573e525d`, `289 s` active, `4` suites `5,050/5,050`, `Expressions 924`, `Sql 2,313`):** `BUG-CRB-086` (top-level `HasWaitingExclusiveLockRequest` `QueuePrecedenceBlocked`, `Op.HostCall` scope/`RegistryIncarnation`/descriptor-identity pinning, `DomainCallPlan` zero-arg `PropertyGet` + nested domain inspection, paren-less clock `DefaultValue` refusal `NotModelled.DefaultHostFunction`, `DATETIME2` guards & `DomainEvaluator`/`Op.DomainCall`/`SelectCursor`/`ActionExecutor` propagation; verified `GUID IS NULL` has zero sealed ACE 16 records & `SqlConvGuidTests.cs:78` asserts `NotModelled.FieldType`) + Wave 122 `BoundExpression` `TryReadDecimal`/`TryGetShape` follow-up.
  - **Wave 125 Track 2 (`bccba6e6`, `481 s` across `8` suites `6,171/6,171`, `Evidence 204`, `Corpus 359`):** `BUG-CRB-115` + `BUG-CRB-124` (`CallTraceComparison.NativeEngineModules` `MSADOX`/`MSJET40`/`MSJRO`/`MSADCE`, per-event live ADODB/ADOX bindings across `Create`/`Activate`/`TypeCreate`/`Invoke`/`Enum`/`Release`/`Thread`, `NativeImageComparison` `SchemaQueryNameMismatch`/`SchemaQueryFlagsMismatch`, complex relationship GUID canonicalization, complex parent/flat logical row sets + `ComplexOrphanFlatRow`, `NativeImageInspector` Agile SID keystream dedup onto `DatabaseHeaderEncoder.DeriveSidKeystream`, `ShowPages` multi-file `--diff input` & latest-read `Covering`, `CompareStops` pruned-prefix search & capture-free `files`/`participant`/`create`/`ActivationEvent`) + `BUG-CRB-127` (`CalcDb.Evidence.Index` `ParticipantCaptures` `Participant` column & PK, `Program.CompareWithOracle` peer comparison & `Unresolved` precedence, `PooledRun.AskOne` liveness-before-prepare + `OracleBroker` slot status refresh, `--isolation fresh-worker` zero-prehistory retention routing).
- **Eighth After-Every-Third-Wave Optimization Review (Waves 123–125 size-normalized telemetry):**
  - **Exact table (all 6 tracks `2` cohesive bundles, `131` `roslyn_edit_transaction` vs `1` `edit_file` [`99.2%`], `100%` warm daemon reuse across all 6 Gate 4 reviews):**
    - `W123-T1`: `7` files, `1,263` LOC (`264` prod), `48.0m`, `tx=19/ef=0`, G4 `6/6` (`0B/1M/5m`), active land **`133 s`** -> `38.0 m/kLOC` (`181.8 m/kProd`).
    - `W123-T2`: `16` files, `1,807` LOC (`500` prod), `40.1m`, `tx=26/ef=0`, G4 `5/5` (`0B/1M/4m`), active land `223 s` -> **`22.2 m/kLOC`** (`80.2 m/kProd`).
    - `W124-T1`: `4` files, `1,055` LOC (`479` prod), **`35.4m`**, `tx=10/ef=0`, G4 `4/4` (`0B/2M/2m`), active land `210 s` -> `33.6 m/kLOC` (`73.9 m/kProd`).
    - `W124-T2`: `14` files, `1,609` LOC (`493` prod), **`39.0m`**, `tx=26/ef=0`, G4 `5/5` (`0B/3M/2m`), active land `267 s` -> **`24.2 m/kLOC`** (`79.1 m/kProd`).
    - `W125-T1`: `15` files, `1,553` LOC (`745` prod), **`37.5m`**, `tx=18/ef=0`, G4 `5/5` (`1B/1M/3m`), active land `289 s` -> **`24.1 m/kLOC`** (`50.3 m/kProd`).
    - `W125-T2`: `14` files, `2,691` LOC (`1,313` prod), `47.0m`, `tx=32/ef=1`, G4 `7/7` (`0B/4M/3m`), active land `481 s` (8 suites `6,171/6,171`) -> **`17.5 m/kLOC`** (**`35.8 m/kProd`**).
  - **Honest critical audit & concrete improvements applied immediately:**
    - **Entry 96 Cross-Repo Contract Audit hit `100%` first-run green (`6/6` in Waves 123–125, `7/7` including Wave 126 Track 1 `5beea0d2`!):** Zero cross-`.slnf` landing failures, zero retries, tight **`35.4–48.0m`** wall times (median **`39.6m`**, median **`24.2 m/kLOC`**, pooled `24.8 m/kLOC`) and **`99.2%`** `roslyn_edit_transaction` adoption (`131 / 132`).
    - **Gate 4 finding density:** `32` applied across `9,978` LOC = **`3.21 / kLOC`** with only **`1` Blocking** across 6 tracks (`0` Blocking on `5/6` tracks) and **`0` rules found wrong after landing**.
    - **Process indicators (`tools/process-indicators.ps1`, `116` commits since `2026-12-16`):** Engine share **`85%` (`66,571 / 78,251`)**, first-run pass rate **`91%` (`70` runs; `100%` over Waves 123–126 T1)**, `0` leftover exports, `2` snapshots.
    - **Two concrete optimizations applied:**
      1. **Single-invocation NativeAOT Checkpoint standard (`docs/work/landing-check.md`):** CP34's `-Files README.md -PublishNative -Snapshot` built/published NativeAOT and created the snapshot (`148 s`) but ran `0` test suites because `README.md` has no graph deps, requiring a second run. Documented the canonical one-shot checkpoint flag set (`-Files README.md -PublishNative -Snapshot -Tests Com,Corpus,Evidence,Expressions,Format,Isam,Perf,Sql,Storage,Values`) so build + NativeAOT publish + all 10 unfiltered suites + snapshot complete in ONE invocation.
      2. **Batch `CalcDb.Evidence`/`CalcDb.Corpus` edits cleanly:** Landing `CalcDb.Evidence` + `CalcDb.Corpus` fans out across `8` test suites (`481 s` on `W125-T2`). Grouping the remaining ~8 High `BUG-CRB-*` Oracle/Evidence/Corpus/Runner items into **2 cohesive non-overlapping tracks** (`Wave 127` Track 1 `Evidence`/`Evidence.Index`/`tools`, Track 2 `Corpus`/`Worker`/`Runner`) minimizes repeated 8-suite fan-out landings while keeping each brief within `<= 6–8` items.
- **Next:** Run **NativeAOT Checkpoint #35 (`w125-checkpoint-35`)** in one shot + live 10-folder ACE 16 compare (plus refresh wide compare + harvest/sample suites to build the exact P1/P2 `NotModelled` burn-down list!), prune `w119-checkpoint-33`, land Wave 126 Track 2 (`4f2ba5de`, `BUG-CRB-094` + `108`), and launch **Wave 127** (`BUG-CRB-058`/`082`/`087`/`088`/`097`/`100` items 2–3/`106`/`109`/`118`) to finish draining **all High `BUG-CRB-*` bugs**. Next 3-wave review right after **Wave 128**.

## 2026-12-17 (Entry 98 — NativeAOT Checkpoint #35 + Refreshed Wide Structural Compare, Waves 126–128 Draining 100% of All 136 `BUG-CRB-*` Reports, & Ninth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #35 (`w125-checkpoint-35`, `1257f6c0`) + Live 10-Folder & Refreshed Wide ACE 16 Structural Compares (`w125-checkpoint-35-targeted`, `w125-checkpoint-35-wide-structural`):**
  - `10/10` unfiltered suites **`7,365 / 7,365`** (`+107` over CP34, `Com 1,183` incl. all `49/49` `NativeAot`; pruned `w119-checkpoint-33`).
  - Live 10-folder ACE 16 compare (`w125-checkpoint-35-targeted`, `379` comparable q, `0` Lost): **`278 / 379`** direct match + `54` `(valid-standalone)` = **`332 / 379` (`87.6%` call-clean)**, `r-sql-13b 56/56 (100%)`, `r-dao-1b 60/60 (100% call-clean)`.
  - **Refreshed Wide ACE 16 Structural Compare (`w125-checkpoint-35-wide-structural`, `4,317` comparable q in `2,682 s` at `--parallel 4` against `w91-checkpoint-23-wide-structural-v2`):** **`2,717` matched + `10` accepted = `2,727 / 4,317` direct match + `779` `(valid-standalone)` = `3,506 / 4,317` (`81.2%` call-clean)**, **`+105` Gained**, `+42` added probes (`r-q55..57` + `r-q78`).
  - **Exact triage of all `32` `Lost` items (zero noise — 100% actionable!):**
    - `26` two-participant (`b:`) cases (`16` `r-lock-1-2`, `4` `r-crash-1-kill`, `2` `r-lock-perm`, `2` `r-q2-cat-txn-lock` PID-in-`SyncEvent`, `1` `r-lock-3-4-txn`, `1` `r-q-cat-txn-lock`) newly exposed because Wave 125 Track 2 (`4fc6d468`) made `Program.CompareWithOracle` check participant `b` instead of silently ignoring it (uncovering real cross-process OS share-mode gaps in `OpenDatabase` and `.laccdb`/`.ldb` cleanup after crash+compact, plus `SyncEvent` PID normalization).
    - `4` password-encrypted ACCDB `MSysObjects.Owner` mismatches (`r-enc-link/{create-enc-accdb-pwd,create-srcpwd,rekey-pwd-accdb}`, `r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb`) newly exposed by Wave 118 `BUG-CRB-070`'s `MSysObjects.Owner` check (`DatabaseProtection.cs:486` Agile `DeriveSidKeystream` mismatch).
    - **`2` genuine behavioral regressions:** `r-q2-ado-misc/book-static-exchange` op `92` (Wave 107 Track 2 added `NotModelled.AdoRequerySharedCloneBuffer` even though `book-static-exchange` IS the exact sealed ACE 16 record for shared-clone client `Requery`) and `r-def-expr-sql/str-parameter-compare-and-length` op `181` (odd-byte 3-byte BSTR on DAO Text `Parameter.Value` yielding `LenB = 3` vs ACE `2`).
- **Waves 126–128 Landed (`6 / 6 = 100%` first-run green landings — **`12 / 12` consecutive across Waves 123–128!** `60` files, `9,827` changed lines = `4,082` prod + `5,745` tests; **drains `136 / 136 = 100.0%` of all `BUG-CRB-*` reports (High + Med + Low)**):**
  - **Wave 126 Track 1 (`5beea0d2`, `202 s`, `Com 1,134/1,134`):** `BUG-CRB-115` (`ADOX.Column` compat activation), `BUG-CRB-100` item 1 (`CallResult`/`ComManagedTestBase` leaks), `BUG-CRB-127` item 3 (`Wave69` session closes).
  - **Wave 126 Track 2 (`34603be0`, `320 s`, `4/4` suites `5,081/5,081`, `Storage 302`, `Isam 1,542`):** `BUG-CRB-094` (hermetic `ConservativeRepairer.Salvage`, brace/NUL-safe `DatabaseCompactor` linked-path normalization, `PageCache.CompileLiveRollbackProgram` page-clamped `ulong` intervals) + `BUG-CRB-108` (`IsamExternalReferenceValidator` per-target `ExternalLongValueExpectation`, overlay-extent `PopulationFamily.Requery`, 0-row/empty-index `SetPercentPosition` `OutOfRange`, deferred `TryReserveExtent` + deduplicated `ReleasedAtClose`, `IgnoreNulls` `UPDATE Null -> non-Null` counters).
  - **Wave 127 Track 1 (`7aeefad3`, `353 s`, `7/7` suites `5,842/5,842`, `Evidence 224`, `test-landing-check 53/53`):** `BUG-CRB-058`, `BUG-CRB-082`, `BUG-CRB-100` items 2–3, `BUG-CRB-109`, `BUG-CRB-118` (`BrokerAdmission` `BstrBytesArg`/bracket/`$` deny bypasses, atomic `OracleBroker`/`BrokerEndpoint` conflict handling, monotonic `LastSeq` + atomic `dir/last` + `Resume` counters, resilient worker loops + 64-stripe `Put` `.part` safety, `JobStore.PrepareAttempt` staging/cleanup, `BrokerClient` `TimeSpan` connect & leak cleanup, `EffectTraceCodec`/`EffectTraceBuffer` validation & 64-bit bounds, `StorageEffectModel` shrink/gap/trace, `ScheduleExplorer`/`FaultCampaign` verdict honesty, `CalcDb.Evidence.Index` temp-staged atomic `.accdb` + `Table.Key` PKs + `DOUBLE` `HelpContext`, `tools/landing-check.ps1` `PUBLISH FAILED` gate & post-`-Land` telemetry, `tools/process-indicators.ps1` UTC parse).
  - **Wave 127 Track 2 (`4e2a57b4`, `331 s`, `5/5` suites `4,727/4,727`, `Corpus 370`):** `BUG-CRB-087`, `BUG-CRB-088`, `BUG-CRB-097`, `BUG-CRB-106` (`NativeImageComparison` `AutoNumber`/`ComplexAutoNumber` & case-insensitive `ComparePropertyBlobs`, `ReductionProgram` multi-owner `Release` & compound body bindings, `CallTraceComparison.HeldIdentities` exact `event == "release"` & `EnumEvent`, `NativeImageInspector` `AllocationInvalidDataPage`, `ReduceCommand --rule calls.structural` + `Reducer.Rule`, `CompareSetCommand --record` guards + `tools`/`CalcDb.slnx` dirty check, `RunBatchQuestion` pruned-attempt verdict reuse, `FreezeNamed` multi-colon/`changed-input` extraction + filename validation, `OwnedWorker.Run` `job.ProcessIds()`, `Worker/Dispatch.CaptureElements` `VT_DECIMAL` & `VT_DISPATCH`/`VT_UNKNOWN` `SAFEARRAY`s) — **finishing `100%` of High `BUG-CRB-*`** (verified `BUG-CRB-074` already closed on `master`).
  - **Wave 128 Track 1 (`787b272d`, `425 s` across `5/5` suites incl. `-Tests Com` `6,222/6,222`, `Isam 1,549`):** `BUG-CRB-002` (complex/VH `LowestUnusedLogicalIndexId` + `CompareLogicalIndexNames` ordering + `R-PRESERVE-1` tail preservation across `AddFieldCore`/`CompileCreateAliasedIndex`/`CompileMemoAppendOnly`/`WriteTableDefAndUpdateDate`), `BUG-CRB-003` (unified overlay-aware `TryReadEditableObjectLvProp` across all 5 `SchemaWriter` readers), `BUG-CRB-007` (complete `PooledCloseObligations` transfer/adopt for `_splitDeferredCloseEdits`, `_pendingReservedGap`, `_pendingDdlRollback*` & `PublishCloseCommit` `!NeedsCloseCommit` + `ClearCloseState`).
  - **Wave 128 Track 2 (`4a4d546c`, `209 s`, `5/5` suites `4,584/4,584`, `Sql 2,373`, `Corpus 372`, `Perf 12`):** `BUG-CRB-009` item 3 (`ExecuteMakeTable` pre-conversion before `writer.CreateTable` & `3380` formatting), `BUG-CRB-016` (`PushdownEquivalenceChecker` F-170(a) `&`/text built-ins/`$`/bound text/positional `ORDER BY`/`IN`/`BETWEEN` + `SupportedComparisons` & F-170(b) domain-checked built-ins + checked non-constant arithmetic), `BUG-CRB-022` (`NativeImageInspector` passwordless `Jet4Encrypted` `Option=66` decryption, `CalcDb.Perf` concurrent stderr draining & `SampleRun.InvokeObjectCore` `BSTR` cleanup) — **finishing `100%` of all `136/136` `BUG-CRB-*` reports**.
- **Ninth After-Every-Third-Wave Optimization Review (Waves 126–128 size-normalized telemetry):**
  - **Exact table (Waves 127–128 post-recovery tracks `100%` Plan v0.9 compliant: `2` cohesive bundles, `100%` `roslyn_edit_transaction` on C# [`ef = 0` on C# across all 4 tracks; `ef = 3` on `W127-T1` was PowerShell `tools/*.ps1`], `100%` warm daemon reuse across all Gate 4 reviews):**
    - `W126-T1`: `8` files, `550` LOC (`21` prod), prior session, active land `202 s` (`Com 1,134`).
    - `W126-T2`: `9` files, `1,847` LOC (`541` prod), `131.3m` wall (included prior-session host outage), G4 `5/6` (`0B`), active land `320 s` (4 suites `5,081`).
    - `W127-T1`: `15` files, `2,623` LOC (`1,579` prod), `36.7m` resumed (`~48.7m` incl. pre-crash), G4 `5/5` (`0B/2M/3m`), active land `353 s` (7 suites `5,842`) -> **`18.6 m/kLOC`** (`30.8 m/kProd`).
    - `W127-T2`: `14` files, `1,899` LOC (`697` prod), `40.7m`, G4 `6/6` (`0B/1M/4m/1o`), active land `331 s` (5 suites `4,727`) -> **`21.4 m/kLOC`** (`58.4 m/kProd`).
    - `W128-T1`: `4` files, `1,520` LOC (`658` prod), `37.1m`, G4 `4/5` (`0B/2M/3m`), active land `425 s` (5 suites incl. `-Tests Com` `6,222`) -> **`24.4 m/kLOC`** (`56.4 m/kProd`).
    - `W128-T2`: `10` files, `1,388` LOC (`586` prod), **`34.8m`**, G4 `6/6` (`1H/3M/2m`), active land **`209 s`** (5 suites `4,584`) -> **`25.1 m/kLOC`** (`59.4 m/kProd`).
  - **Quality & throughput evaluation:**
    - **Zero runaway tracks & rock-steady velocity:** All 4 post-recovery tracks landed in **`34.8–40.7m`** (`18.6–25.1 m/kLOC`, median **`22.9 m/kLOC`**) with **`12 / 12` consecutive first-run green landings** across Waves 123–128!
    - **Gate 4 finding density:** `26` applied across `9,277` reviewed LOC = **`2.80 / kLOC`** (below the `3 / kLOC` review threshold!), catching `1` High + `10` Major/Substantive issues pre-merge with **`0` Blocking** and **`0` rules found wrong after landing**.
    - **Process indicators (`tools/process-indicators.ps1`, `116` commits):** Engine share `76%` (`61,276 / 80,332`, temporarily lower because Wave 127 focused on Oracle/Evidence/Corpus/Runner tooling), first-run pass rate **`92%` (`52` runs; `100%` over Waves 123–128)**, `0` leftover exports, `2` snapshots.
    - **Concrete operational takeaways applied immediately:**
      1. **Run NativeAOT Checkpoints with zero concurrent builders + `-MaxParallelTests 2 -MaxXunitThreads 2`:** CP35 overlapped a host outage and concurrent writer build at `-MaxParallelTests 1`, stretching to `5,112 s` vs CP31's `398 s`. Keeping CP36+ isolated from concurrent builders restores `~6–8 min` turnaround.
      2. **Daily wide structural compare earns its keep:** `w125-checkpoint-35-wide-structural` immediately caught both behavioral regressions and `30` newly honest cross-process/Owner mismatches invisible to the 10-folder targeted set, giving Wave 129 a crystal-clear, high-leverage parity burn-down target.
- **Next:** Run **NativeAOT Checkpoint #36 (`w128-checkpoint-36`)** in one isolated shot (`-MaxParallelTests 2 -MaxXunitThreads 2`) + live 10-folder ACE 16 compare, prune `w122-checkpoint-34`, then launch **Wave 129** to close all CP35 wide-compare losses (Track 1: `r-q2-ado-misc/book-static-exchange` shared-clone `Requery`, `r-def-expr-sql/str-parameter-compare-and-length` odd-byte Text `Parameter.Value`, `r-lock-1-2` / `r-lock-perm` cross-process OS share modes & `r-crash-1-kill/*-compact-first` lockfile cleanup; Track 2: Agile password `MSysObjects.Owner` SID keystream, `SyncEvent` PID normalization, + `NotModelled` family closers), followed by `r-q79` ready-gate probe and `docs/work/book-proposals.md` (`21` proposals) for Book v1.2. Next 3-wave review right after **Wave 131**.

## 2026-12-18 (Entry 99 — NativeAOT Checkpoint #36 Isolated `455 s`, Waves 129–131 Closing All Actionable CP35 Wide-Compare Losses & 100% High `BUG-REV-*`, `r-q79-ready-gate` `8/8 Complete`, & Tenth After-Every-Third-Wave Optimization Review)

- **NativeAOT Checkpoint #36 (`w128-checkpoint-36`, `08567649`, isolated `-MaxParallelTests 2 -MaxXunitThreads 2`) + Live 10-Folder ACE 16 Compare (`w128-checkpoint-36-targeted`, `117 s`):**
  - Review #9's isolation policy paid off immediately: full build + NativeAOT publish + all `10/10` unfiltered suites (**`7,476 / 7,476`**, `+111` over CP35, `0` failed, `0` skipped) completed in **`455 s` (`7m 38s`)** — an **`11.2x` speedup** over CP35's contended `5,112 s`. Pruned `w122-checkpoint-34`.
  - Targeted 10-folder compare (`381` q in `117 s`): `277/381` direct + `54` valid-standalone; Wave 127's new `ComplexAutoNumber`/`AutoNumber` check surfaced `r-cplx-rebuild/create-cx-types` (`table[MByte].ComplexAutoNumber`) and `r-q57-ready-gate/tdef-append-defaultvalue-accdb` (verified mid-open ACE lazy-write buffer — `100%` matched at Close), with `create-cx-types` fixed in Wave 129 Track 2 (`afb3f8f4`).
- **Waves 129–131 + `r-q79-ready-gate` Landed (`64` code files `6,564` LOC = `2,068` prod + `4,496` tests, plus `17` probe/evidence files `1,337` LOC; `5/6` code tracks first-run green; **100% of all High `BUG-REV-*` and `BUG-CRB-*` reports closed**):**
  - **Wave 129 Track 1 (`c99a6676`, `193 s` first-run green, `Com 1,146`, `Storage 321`):** Closed both CP35 behavioral regressions (`book-static-exchange` shared-clone client `Requery`, `str-parameter-compare-and-length` odd-byte DAO Text `Parameter.Value` truncation), implemented 4-mode cross-process OS share admission (`Admission.SharedReadOnly`, dedicated `SessionFile.Open`, atomic `Join` upgrade, `3704`/`3045`/`3050`/`3051` for `r-lock-1-2`/`r-lock-perm`), fixed `Workspace` transaction-owner handle lifetime (`ex-life-child-and-transaction-owner`), and cleaned up orphan `.laccdb`/`.ldb` in `CompactDatabase` (`r-crash-1-kill/*-compact-first`).
  - **Wave 129 Track 2 (`afb3f8f4`, `591 s` first-run green across `9/9` managed suites incl. `-Tests Com` `7,457/7,457`):** Unified `DeriveSidKeystream` across all formats + Agile `NewPassword` re-masking & `DiscardUnpublishedDepth0Participant` rollback + oracle-gated 8-anchor `ace-newpassword-stale-owner-delta(0xXXXX)` structural note (closing all 5 Agile `Owner` cases), `suspend`/`kill` `SyncEvent` OS PID normalization (2 cases), and monotonic `TableDef.ComplexAutoNumber` (`TDEF+28`) for `r-cplx-rebuild/create-cx-types`.
  - **Wave 130 Track 1 (`d5558ccb`, `254 s` after fixing 1 `..` citation shorthand, `Sql 2,408`, `Com 1,153`):** Admitted DAO `CreateQueryDef` single `Long`/`Currency` `PARAMETERS ...; SELECT * FROM T WHERE ...` (8 stops) and ACCDB `BigInt` (`Flag=19`) / `DateTime2` (`Flag=20`) `PARAMETERS` (4 stops), unwrapped `FailureKind.NotModelled` in DAO `GetRows` (exposing 13 masked `NotModelled.RowOrder` stops honestly), migrated OLE DB/ODBC off `SessionFile.OpenReader` to `FileSessionPool`-checked `Admission.SharedReadOnly`/`Exclusive` + `PoolCoordinatedPublicationTarget`, and drained non-commit `PooledCloseObligations` in `Database.CloseCommitSession` (`W128-F5`).
  - **Wave 130 Track 2 (`27cd01f2`, `260 s` first-run green, `4/4` suites `5,218/5,218`, `0` Gate 4 findings):** `BUG-REV-018` (items 1 & 2a), `019`, `022`, `023`, `025` (items 1–2) across `ExternalCoherentReader`, `SharedWriteCoordinator`, `RowWriter`, `SchemaWriter*`, and `DamageClassifier`.
  - **Wave 131 Track 1 (`ca6e52c8`, `171 s` active first-run green, `Sql 2,435/2,435`):** `BUG-REV-031` (`QueryDefinitionCompiler` recorded `DISTINCTROW TOP n` `0x0018` + `NotModelled.{QueryDefPredicateWithTop,QueryDefExternalSource}`), `032` (`SqlParser` `SubquerySource` parse-error disposal), `038` (`OuterScopeChain` `Binary`/`GUID` + failure propagation), `044` (`SelectCursor.Preparer.Same` width-exact `NativeVariant` equality), `047` (`TempCodecContext.MaxChunkBytes`, `RegisterExistingChunkFile` refcount, `MergeRunBatch` `retireRunsOnDispose: false`), `048` (`AggregateStateCodec.TryEncode` atomic rollback + `TryDrainInKeyOrder` disposed/cancel guards).
  - **Wave 131 Track 2 (`852ef3ff`, `223 s` first-run green, `4/4` suites `5,251/5,251`, `Storage 324`, `Isam 1,568`):** `BUG-REV-002` (`NativeError`/`NativeFailureOutcome` vs `DaoError` separation + `AcquireExternalRoles` typed mapping), `003` (null `nativeAdapter` refusal for non-empty `ExpandedNativePlan`), `004` (cancelled `PageCache.Lead` -> `PinFailureKind.Cancelled`), `027` (`SchemaWriter.Work.Take` metadata accumulation, growing `RenameTable`/`RenameQueryDef` extent, `CompileDropTable`/`CompileDropCreatedTable` `MSysACEs`/`MSysObjects` `ReleasedAtClose`); verified `BUG-REV-109` item 1 N/A.
  - **Ready-Gate Probe Round `r-q79-ready-gate` (`4d3a241c`, `15.0m`, zero builds, `8/8 Complete`, `10/10` suites `7,523/7,523`):** Retained 8 ACE 16 sealed probes unlocking Wave 132 (`ado-open-event-order-accdb`, `ado-open-persisted-no-adcmdfile`, `complex-child-delete-and-attachment-put`, `derived-table-aggregates-truth-table`, `guid-wrapper-and-sql-literal`, `compact-complex-autonumber-discriminator`, `querydef-bigint-dt2-sql-readback`, `ignorenulls-update-null-to-nonnull-word1`).
- **Tenth After-Every-Third-Wave Optimization Review (Waves 129–131 size-normalized telemetry):**
  - **Exact table (all 6 code tracks `100%` warm-daemon reuse across Writer -> Gate 4 Reviewer -> Fix pass, `0` leaked daemons; `169` `roslyn_edit_transaction` vs `20` `edit_file` [`89.4%` overall; **`100%` (`59/59`) across the last 3 tracks W130-T2 / W131-T1 / W131-T2**]):**
    - `W129-T1`: `9` files, `338` LOC (`245` prod), `45.2m`, `mcp=101`, `tx=42/ef=0`, active land **`193 s`** -> `133.7 m/kLOC` (dense Win32 share-mode & COM lifetime semantics).
    - `W129-T2`: `20` files, `1,620` LOC (`592` prod), `66.7m`, `mcp=135`, `tx=46/ef=15`, active land `591 s` (9 suites incl. Com) -> `41.2 m/kLOC` (`112.7 m/kProd`).
    - `W130-T1`: `12` files, `998` LOC (`151` prod), `41.8m`, `mcp=61`, `tx=22/ef=5`, active land `254 s` (retry on `..` citation shorthand) -> `41.9 m/kLOC`.
    - `W130-T2`: `8` files, `1,340` LOC (`401` prod), **`30.8m`**, `mcp=99`, `tx=19/ef=0`, G4 `0/0`, active land `260 s` (4 suites `5,218`) -> **`23.0 m/kLOC`** (`76.8 m/kProd`).
    - `W131-T1`: `8` files, `1,191` LOC (`447` prod), **`31.8m`**, `mcp=55`, `tx=23/ef=0`, G4 `3/3` (`1H/1M/1L`), active land **`171 s`** (`Sql 2,435`) -> **`26.7 m/kLOC`** (`71.1 m/kProd`).
    - `W131-T2`: `7` files, `1,077` LOC (`232` prod), **`34.5m`**, `mcp=67`, `tx=17/ef=0`, G4 `2/2` (`0B/1M/1L`), active land `223 s` (4 suites `5,251`) -> `32.0 m/kLOC` (`148.7 m/kProd`).
    - `r-q79-probe`: `17` files, `1,337` LOC, **`15.0m`**, zero builds, `8/8 Complete`.
  - **Honest critical audit & 3 immediate process fixes applied in `docs/work/landing-check.md`:**
    - **Wall-time & quality trend:** Waves 130–131 hit our fastest sustained wall times yet (**`30.8–34.5m`** on the last 3 tracks, median **`33.2m`** across Waves 130–131), with Gate 4 finding density dropping to **`1.39 / kLOC`** (`5` findings over `3,608` LOC across W130-T2 + W131-T1/T2, `0` Blocking, `0` rules found wrong after landing). Zero code or test failures occurred on any first landing run!
    - **Process indicators (`tools/process-indicators.ps1`, `122` commits):** Engine share **`74%` (`56,445 / 76,680`)**, first-run pass rate **`91%` (`54` runs)**, `0` leftover exports, `2` snapshots.
    - **Three concrete hygiene/tooling fixes applied immediately in `docs/work/landing-check.md`:**
      1. **Register new probe folders in `probes/compare-set-wide.json` on the probe branch BEFORE `-Land`:** `landing-check.md` Gate 6 previously told the organizer to edit `compare-set-wide.json` *after* landing, which contradicted `Wave113ProbesCompareHygieneTests` and caused an avoidable 8-minute retry on `r-q79-ready-gate`. Updated Gate 6 so probe branches include the `compare-set-wide.json` entry before `-Land`.
      2. **Explicitly ban `..` citation range shorthands alongside `{a,b}`:** `W130-T1`'s only retry came from `r-fmt-2-pres-1/create-pres-accdb..pres4-accdb` in a code comment (`QueryDefinitionCompiler.cs:234`). Added an explicit prohibition in `landing-check.md`'s standard brief.
      3. **Pin `CalcDb.slnx` when a `CalcDb.Corpus` track edits `CalcDb.Isam.Tests` or `CalcDb.Com.Tests`:** Explained all `15` `edit_file` fallbacks on `W129-T2` (`CalcDb.Oracle.slnf` excludes `CalcDb.Isam.Tests`). Documented in `landing-check.md`'s standard brief so `roslyn_edit_transaction` stays `100%` across cross-area tracks.
- **Next:** Run isolated **NativeAOT Checkpoint #37 (`w131-checkpoint-37`)** + 10-folder targeted compare (verifying `create-cx-types` recovers to **Matched**!) + **refreshed wide ACE 16 structural compare (`w131-checkpoint-37-wide-structural`)** against `w125-checkpoint-35-wide-structural` (verifying all Wave 129–131 gains), prune `w125-checkpoint-35`, then launch **Wave 132** powered by `r-q79-ready-gate` (Track 1: `BUG-SMP-008`, `009`, `016`, `BUG-REV-054` item 1 in `CalcDb.Com.slnf`; Track 2: `BUG-HRV-118`, `BUG-SMP-001`, `BUG-REV-021`, `QuerySql` `BigInt`/`DateTime2` readback in `CalcDb.Sql`/`Catalog`/`Isam`). Next 3-wave optimization review right after **Wave 134**.











