// Read-only research probe. No authentication, network, IPC, titles or IDs in output.
// Run with a Node runtime supporting node:sqlite and all CODEX_* variables removed.
import fs from 'node:fs';
import { DatabaseSync } from 'node:sqlite';

const databasePath = process.argv[2];
if (!databasePath || process.argv.length !== 3) {
  console.error('Usage: node probe-chatgpt-catalog.mjs <codexHome>/sqlite/codex.db');
  process.exit(2);
}
if (Object.keys(process.env).some(key => key.toUpperCase().startsWith('CODEX_'))) {
  console.error('Remove CODEX_* variables before running this standalone probe.');
  process.exit(2);
}
const utcSeconds = value => value == null ? null : new Date(value * 1000).toISOString();
const utcMilliseconds = value => value == null ? null : new Date(value).toISOString();
let db;
try {
  if (!fs.statSync(databasePath).isFile()) throw new Error('Not a file');
  db = new DatabaseSync(databasePath, { readOnly: true });
  db.exec('PRAGMA busy_timeout=2000; PRAGMA query_only=ON; BEGIN');
  const tables = db.prepare("SELECT name FROM sqlite_master WHERE type='table'").all().map(row => row.name);
  const selectedTables = ['local_thread_catalog', 'local_thread_catalog_hosts',
    'local_thread_catalog_sync_state', 'local_thread_catalog_history_coverage',
    'local_thread_catalog_scan_checkpoints', 'local_thread_catalog_scan_entries'];
  const schemas = Object.fromEntries(selectedTables.filter(name => tables.includes(name))
    .map(name => [name, db.prepare('SELECT name,type FROM pragma_table_info(?)').all(name)]));
  const required = ['host_id', 'thread_id', 'display_title', 'source_updated_at', 'source_kind', 'missing_candidate'];
  if (!required.every(name => schemas.local_thread_catalog?.some(column => column.name === name)))
    throw new Error('Unsupported schema');
  const rows = db.prepare(`SELECT COUNT(*) AS rows,
      SUM(c.source_kind='chatgpt') AS chatgptSourceRows,
      SUM(c.thread_id IS NOT NULL AND c.thread_id<>'') AS nonemptyIds,
      SUM(length(c.thread_id)=36 AND substr(c.thread_id,9,1)='-'
        AND substr(c.thread_id,14,1)='-' AND substr(c.thread_id,19,1)='-'
        AND substr(c.thread_id,24,1)='-' AND length(replace(c.thread_id,'-',''))=32
        AND replace(c.thread_id,'-','') NOT GLOB '*[^0-9a-fA-F]*') AS uuidShapeIds,
      SUM(c.display_title IS NOT NULL AND c.display_title<>'') AS nonemptyTitles,
      SUM(c.source_updated_at IS NOT NULL) AS nonnullUpdated,
      SUM(c.project_id IS NOT NULL AND c.project_id<>'') AS nonemptyProjects,
      SUM(c.missing_candidate<>0) AS missingCandidates,
      SUM(c.source_updated_at < unixepoch('now')-2592000) AS olderThanThirtyDays,
      MIN(c.source_updated_at) AS oldestUpdatedSeconds,
      MAX(c.source_updated_at) AS newestUpdatedSeconds
    FROM local_thread_catalog c JOIN local_thread_catalog_hosts h USING(host_id)
    WHERE h.host_kind='chatgpt'`).get();
  const partitions = db.prepare(`SELECT COUNT(*) AS chatgptHostCount,
      SUM(host_id LIKE 'chatgpt:%:%') AS accountAndUserPartitionShapeCount
    FROM local_thread_catalog_hosts WHERE host_kind='chatgpt'`).get();
  const sourceKindCounts = db.prepare(`SELECT CASE WHEN source_kind IN
      ('chatgpt','vscode','cli','exec','appServer','subagent') THEN source_kind ELSE 'other' END AS sourceKind,
      COUNT(*) AS rows FROM local_thread_catalog GROUP BY 1`).all();
  const sync = db.prepare(`SELECT s.initial_build_complete,s.watermark_updated_at,
      s.last_full_reconciled_at,s.observation_sequence
    FROM local_thread_catalog_sync_state s JOIN local_thread_catalog_hosts h USING(host_id)
    WHERE h.host_kind='chatgpt' LIMIT 50`).all().map(row => ({
      initialBuildComplete: row.initial_build_complete === 1,
      watermarkUtc: utcSeconds(row.watermark_updated_at),
      lastFullReconciliationUtc: utcMilliseconds(row.last_full_reconciled_at),
      observationSequence: row.observation_sequence
    }));
  const counts = {};
  for (const name of selectedTables.slice(3)) {
    if (!tables.includes(name)) continue;
    // The table name comes from the fixed allowlist above.
    counts[name] = db.prepare(`SELECT COUNT(*) AS count FROM ${name} s
      JOIN local_thread_catalog_hosts h USING(host_id) WHERE h.host_kind='chatgpt'`).get().count;
  }
  const columns = schemas.local_thread_catalog.map(column => column.name);
  console.log(JSON.stringify({
    mode: 'standalone read-only local catalog metadata; no network or IPC',
    observedAtUtc: new Date().toISOString(), codexEnvironmentPresent: false,
    queryOnly: db.prepare('PRAGMA query_only').get().query_only === 1,
    schemas, partitions, sourceKindCounts,
    chatgpt: { ...rows, oldestUpdatedUtc: utcSeconds(rows.oldestUpdatedSeconds),
      newestUpdatedUtc: utcSeconds(rows.newestUpdatedSeconds) },
    sync, coverageAndScanRowCounts: counts,
    explicitArchiveColumn: columns.some(name => /archive/i.test(name)),
    explicitDeletedColumn: columns.some(name => /deleted|tombstone/i.test(name)),
    missingCandidateColumn: columns.includes('missing_candidate'),
    completeWebHistoryVerified: false,
    valuesExcludedFromOutput: ['thread IDs', 'titles', 'project IDs', 'account IDs', 'user IDs', 'chat bodies']
  }, null, 2));
  db.exec('ROLLBACK');
} catch (error) {
  console.error(JSON.stringify({ errorType: error?.constructor?.name ?? 'Error',
    reason: 'Read-only catalog probe failed; database path, schema or read permission needs checking.' }));
  process.exitCode = 1;
} finally {
  db?.close();
}
