# Setora development status — 1.0.22

Updated 2026-12-12.

## Legacy index recovery

Three existing ABX working SETs under B: contained nine USER01.PRF directory entries and nine intact OC31 tone records, but only eight KBEG offsets. Opening them previously stopped with “Indexul nu corespunde numărului de înregistrări.” The reader now recovers this specific older Setora layout by walking each complete physical record, decoding it, and requiring the sequence to end exactly at the native FE trailer. It then regenerates native offsets and counts on Save. An incomplete or ambiguous bank is still rejected.

A separate real transfer from Eugenash into a Horia working copy found an older KBD chunk container 0A000000. The selector reader now accepts that version as well as 0A010000. The transfer completed with all four parts.

Verification used all locally available “Set nou” banks on B:; the three ABX banks now read without index errors. The affected USER01.PRF rereads as nine named tones, including Magi DRS !, and its normalized form preserves each compressed record byte-for-byte. The ABX SET opens with nine USER01.PRF programs. Creation of a blank Horia SET and one SOUND transfer to it also completed in isolated copies. No PA4X hardware check was available.

---
# Setora development status — 1.0.21

Updated 2026-12-12.

## Cross-library KBD SET import

- Both original populated destinations and existing working SETs use the same incremental import implementation. Original destinations are copied once; subsequent drops modify only affected files in the working copy.
- Native PRF chunk parsing locates the four keyboard-track selectors in 03000000/0A010000: 09010108 (382 bytes) and 09000008 (242 bytes). The selector at payload +12 is MSB, LSB, and a big-endian program number. Factory selectors and every other keyboard parameter remain unchanged. Supported user melodic selectors map to six banks; user drum selectors map to three banks.
- SOUND readers now use native physical addresses for sparse TLV directories and recognize fixed directories in all user banks. The writer emits occupied positions only, updates bank/slot coordinates, and preserves original records. Allocation reserves existing sounds and all positions referenced by existing keyboard sets.
- Referenced sounds are installed into free compatible SOUND positions. Exact prepared sounds are reused. The four PRF selectors are remapped to their new positions, including Lower and all three Upper parts.
- Dependencies copy referenced multisamples, keyboard zones, drum samples and their PCM records. Sample indexes are remapped, stable IDs are preserved, and conflicting same-ID content fails before any file is committed. Cached multisample numbers are relocated along with their IDs.
- The sample PCM locator is at RAM.KMP sample-entry bytes 104 and 105: zero-based RAM file number and record index. This matches all 15,047 sample records in the supplied Eugenash library. Byte 6 is preserved and is not treated as a PCM file number. Imported sample locators are rewritten; Save also refreshes old locators against the actual PCM records. PCM append allocation respects the one-byte record index.
- The supplied Horia source has 9,399 locators that differ from current PCM placement, despite every ID being present. This is a plausible contributor to analysis time, not an on-device diagnosis of the reported warning.
- Dependency libraries are cached by file inventory and forked before mutation. New PCM records are grouped in an available bank instead of rewriting every PCM bank. A persisted import map reuses previously transferred sounds after checking source and destination inventories and parameter hashes.
- PRF, PCG, KMP and PCM changes are staged and committed together with rollback. A failed transfer does not publish a placeholder tone. Cache-writing failures do not misreport a committed transfer as failed.
- Save carries valid import associations into the local editor cache. Stale whole-library associations are not revived after a cross-library merge.

## Scope and build evidence

The UI layout is unchanged. Release compilation succeeds with zero warnings and zero errors. No new automated tests were added or run. Binary-format inspection used the supplied native files; no PA4X hardware loading, playback, or timing measurement was performed for 1.0.21.

The implementation still rejects unknown keyboard-track versions, mixed fixed/TLV records within one populated bank, missing source dependencies, exhausted physical capacity, and same-ID content collisions. This is not a claim of compatibility with every Korg model, every protected sample library, or every third-party SET. Native sample protection remains intact. Factory-only SOUND libraries without RAM.KMP are not yet handled by the cross-library dependency resolver.

The older timing figures and validation notes below describe their named releases, not 1.0.21.

---

# Prior release notes — 1.0.20

Updated 2026-12-12.

## Native export repair (1.0.20)

The PA4X reported slow Analyzing, not-a-PA-file, and unlinked-sample messages. Inspection found structural errors in the previous writers:

- PRF reading included the eight-byte FE index header in the last tone. Rebuilding could omit that header completely or embed it inside a copied tone.
- Blank PRF/STY/PAD files serialized empty directory records with repeated offsets. New PRF banks had 48 serialized positions but retained the old KEND count. TLV destination addresses were not updated on copy.
- SOUND and PCM writers stored the index length in KBEG's reference field and did not update the containing FE chunk length.

The named-bank writer now separates payloads from the FE index, serializes occupied records only, updates bank/slot addresses, and writes consistent lengths, offsets, and counts. Readers use native positions; the UI still supplies six pages and eight cells per page. Old Setora placeholder banks are accepted for migration without changing their displayed positions. Rename and delete preserve surviving payloads and native addresses.

A bank keeps a uniform native directory format. Combining fixed and TLV entries in the same populated bank is rejected; an empty bank can adopt either source format. Unknown directory metadata is preserved, rather than synthesized.

Save normalizes the containers in a staging folder and checks KMP sample IDs against available PCM records before publishing it. Editor metadata is stored in the local application cache for exported SETs; backup and temporary files are excluded. This does not prune unused samples or remove copy protection.

A repaired copy of the most recent local user export was produced at B:/Setora-export-corectat/Setora-PA4X-corectat.SET. It contains Magi DRS ! and Magi DRS 2. Inspection of the saved artifact found:

- 200 files; 194 native bank/catalogue containers with consistent index structure; 44 empty banks.
- USER01.PRF has two records (2,812 bytes); the other ten USER PRFs are 60-byte empty native containers.
- All 13,391 KMP sample IDs have PCM data. Nine SOUND banks, one RAM.KMP, and 99 PCM files are byte-identical to the user's previous export and its source library.
- No JSON, temporary files, or backups are inside the exported SET.

Release compilation succeeded. No physical PA4X run or load-time measurement is available, and no new automated test suite was added or run for this change. The user does not have the instrument's UnlinkedPCMs.csv report; the exact cause of that instrument warning is not confirmed by the local ID check. The compatibility boundaries below still apply.

## Current implementation

- Native .NET 8 WinForms application, self-contained Windows x64 installer.
- KBD SET imports retain the complete encoded PRF record, including its Upper/Lower settings.
- A new working SET retains a private copy of its template's sample library. The sample-source metadata records the source identity and both file inventories (relative path, length and modification time).
- The first KBD SET import from that unchanged template installs SOUND and updates the chosen PRF bank in place. It reuses the already-copied MULTISMP/PCM folders. A different source requires copying its actual dependency folders.
- Subsequent KBD SET imports from the same verified source update only the affected PRF banks. They do not duplicate the SET or recopy its sample library.
- KorgSetImport.cs stages dependency folders, swaps them with backups, and combines this with the bank-file transaction. Failed imports restore the old folders and bank files.
- KorgSetReader.RefreshBanks reads only changed SOUND or KEYBOARDSET banks. Merger methods return this verified snapshot to the UI, eliminating both full-SET reloads from each incremental import.
- Ordinary SOUND imports use Pa4DependencyMerger to copy/remap their supported RAM.KMP/PCM references. Only changed dependency files are written. This release also uses incremental bank refresh for SOUND.
- New blank SETs discard inherited completed-KBD-import metadata, so their first import always installs the required SOUND data.
- Working SETs carry SETORA-WORKING.json and remain editable in place after reopening.
- Save exports the complete current SET to a selected folder even when the immediate-import queue is empty.
- Unchanged load warnings are not repeated after each committed import. They remain visible when opening a SET.
- MIDI preview requires an external MIDI instrument; this application does not implement a PA4X audio engine.

## Compatibility boundaries

KBD SET imports from sources with different SOUND/sample layouts into an already-populated destination are still guarded. The code does not yet remap the four KBD SET program selections across arbitrary SOUND-bank layouts. Do not describe this release as universal cross-source KBD SET merging.

The KBD source association is checked against source and destination file inventories. Legacy associations are accepted only after comparing SOUND, MULTISMP and PCM file content hashes. Changes to source data at the same path invalidate the association.

The reader can report unsupported or malformed PCG banks. Copying their files preserves the source bytes but does not establish on-device playback compatibility. No physical PA4X playback test was performed for this release.

## Validation

The harness in ../import-performance exercises real Horia and Eugenash data in isolated working directories.

Local single-run timings for the first KBD SET import into an already-created blank SET:
- Horia: 1.0.18 = 27,806 ms; 1.0.19 = 1,127 ms.
- Eugenash: 1.0.18 = 54,888 ms; 1.0.19 = 69 ms.

SET creation is timed separately and is excluded from those first-import figures. Disk cache, antivirus and storage affect these measurements. Raw results are in ../import-performance/results.

The real-data run imports nine KBD records per SET across two banks and all six pages. It checks every imported compressed record, rereads the final SET, compares PCM/KMP hashes before and after subsequent imports, and checks that the original source PRF files were unchanged.

Additional transaction fixtures passed 20 checks covering:
- initial folder/bank rollback after a locked-file failure;
- subsequent two-bank rollback;
- modified source at the same path;
- migration of 1.0.18 metadata;
- delete plus incremental refresh preserving a neighboring tone;
- creating a blank SET from an already-merged SET;
- a different source library into a blank destination;
- ZIP inputs with explicit directory entries;
- byte-for-byte export through Save;
- reopened working SETs;
- SOUND refresh preserving unrelated KBD bank data.

Release publish and installer compilation succeeded.

# 1.0.23

La importul KBD SET între două SET-uri populate, fișierele PCM independente sunt citite și validate în paralel, cel mult patru simultan. Operația păstrează traseul de copiere selectivă SOUND/KMP/PCM și verificările de integritate. Pe copia de lucru Horia cu sursa Eugenash, importul nou „PALERU HORA EU” a durat circa 6 secunde; înainte, „GENERAL GUERINNI” a durat circa 19 secunde pe același sistem (tonuri diferite, deci cifre orientative). Importul unui ton deja în cache a durat circa 0,15 secunde. Coliziunile reale de ID dintre biblioteci rămân oprite explicit, fără modificarea destinației.

