# ADR 001: Read Gold through the completion marker and Athena

Status: accepted, 26 Nov 2026

## Context

Radar needs the pipeline's postings, skills, salaries and skill demand in Postgres. The pipeline
publishes them as Apache Iceberg tables in S3 and, after each run, a completion marker
(`state/pipeline/latest.json`) that names one snapshot id per table. The original plan read Gold
Parquet files from S3 directly.

Reading Iceberg data files directly is wrong in two ways:

- An Iceberg table directory holds files from older snapshots until they expire (30 days), so a
  file listing returns replaced rows next to current ones.
- The marker pins the versions a run committed together. A reader that ignores it can mix
  `fact_job_posting` from one run with `job_detail` from the next.

## Decision

The Loader reads Gold the way the pipeline's own dashboard does:

1. Read the marker, `state/silver/latest.json` and the run's ingestion manifest. Trust the marker
   only when all three name the same run and day and ingestion succeeded.
2. Query each table with Athena `FOR VERSION AS OF <pinned snapshot id>`. Snapshot ids must be
   digits because they are placed in SQL.
3. Assume the pipeline's existing read-only `dashboard-reader` role. It can read published Gold
   and run Athena queries; it cannot write to the lake or change the pipeline.
4. Write everything in one Postgres transaction, upserting on the pipeline's `job_id`.

## Consequences

- No change to the pipeline repo or its IAM: the reader role already covers the new tables
  (`table/<db>_iceberg/*`).
- Each load costs three small Athena queries (about 19 MB scanned on 26 Nov 2026).
- If the pipeline renames a column Radar uses, the Loader fails loudly at mapping time instead of
  loading wrong data. The columns Radar depends on are listed in the pipeline's data dictionary.
- Measured from a home connection in Vietnam (26 Nov 2026): Athena runs the three queries in about
  3 s; downloading the 56.7 MB job result takes about 24 s. Results are read from Athena's CSV
  output file rather than paging `GetQueryResults` (identical data, about 8 s faster). The load is
  network-bound locally and should take seconds when it runs inside AWS (Sprint 4).

## Alternatives rejected

- **Read Parquet files with Parquet.Net**: returns stale rows, see Context.
- **Iceberg-aware reader in .NET**: no maintained library.
- **`UNLOAD` to compressed Parquet**: about 3x smaller, but needs write access to S3, which the
  reader role deliberately lacks.
