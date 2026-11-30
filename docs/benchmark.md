# Benchmarks

Numbers are measured, dated and tied to a setup. Timings from one laptop are indications, not
service-level figures; the load moves into AWS in Sprint 4 and will be measured again there.

## Loader (read side), 26 Nov 2026

Setup: laptop on a home connection in Vietnam, Gold in ap-southeast-1, run `d365bd5a`
(9,150 jobs, 849 skill-demand rows, 60 role-demand rows), `--dry-run`.

| Step | Time | Note |
| --- | ---: | --- |
| Athena execution, 3 pinned queries | 3.1 s / 1.5 s / 1.5 s | Engine time; 19.4 MB scanned by the jobs query |
| Download of the jobs result (56.7 MB CSV) | 24 s | About 2.3 MB/s |
| Whole dry-run, results paged through `GetQueryResults` | 58 s | |
| Whole dry-run, results read from the CSV file | 50 s | Same fingerprint `9635C2AAD96B48FA` |
| Whole dry-run, CSV, three queries in parallel | 54 s | No gain: the download dominates |

## Loader (write side), 27 Nov 2026

Setup: the same laptop, Release build, `pgvector/pgvector:0.8.0-pg16` and `redis:7.4-alpine` in
Docker Desktop. Run `5751f1c7…` (snapshot 26 Nov 2026 UTC): 9,047 jobs, 822 skill-demand rows,
60 role-demand rows.

| Run | Result | Wall time |
| --- | --- | ---: |
| First load into an empty database | 9,047 inserted; 19,225 job-skill links, 822 trend rows, 60 role rows | 109 s |
| Same run again, before the change below | "already loaded", nothing written, but all of Gold read first | 97–108 s |
| Same run again, after the change below | "already loaded", decided from the marker; no Athena query | 8.7 s |
| `--force` reload | 0 inserted, 0 updated, 9,047 unchanged; one `load_runs` row | 93–97 s |

Where a forced reload spends its 93 s: start-up, STS and marker 3.5 s; Athena plus the 56.7 MB
download 85 s (slower than on 26 Nov: same file, about 0.7 MB/s); migration check 6 s; the Postgres
transaction 16 s.

**Change made from this measurement.** The Loader used to read every table before asking Postgres
whether the run was already loaded. It now reads the marker (three small S3 objects), checks
`load_runs`, and runs Athena only when there is something to load. A nightly retry of a loaded run
went from about 100 s and three Athena queries to 8.7 s and none.

The database holds 119 MB after the load (embeddings not yet computed).

## On AWS, 28 Nov 2026

First run on the deployed stack (run `6cb1290d…`, snapshot 27 Nov 2026 UTC, 8,736 jobs), measured from the
function reports in CloudWatch and from a laptop in Vietnam through CloudFront.

| Step | Result |
| --- | --- |
| Export (marker, three Athena queries, snapshot file to S3), first start included | 14.5 s, against 85–100 s from the laptop: the 56.7 MB result now downloads inside AWS |
| Load into an empty RDS database (three migrations, 8,736 inserts, 18,666 job-skill links, 1,637 trend rows) | 33.7 s, 850 MB of 1,024 MB memory used, so the load function goes to 1,536 MB |
| First API request after deployment (`/api/roles`: start, IAM token, connection, EF model) | 5.1 s |
| `/health` once warm, five calls | 92–129 ms |
| `/api/trends?top=5`, warm | 138 ms |

Observed once: the first two `/health` requests right after the load (07:05 UTC) waited 15 s each for a TCP
connection to the database and failed; every request since connected normally. Watched, not yet explained.

## CV matching on AWS, 30 Nov 2026

Run `669a91ff…` (9,015 postings). Vectors existed for 3,945 of them when the CVs were matched. Invented CVs, through
CloudFront from a laptop in Vietnam.

| Step | Result |
| --- | --- |
| Export embeds its first 3,360 texts (seven-minute budget, 240,000 tokens a minute) | 413 s, no throttling, 1,096 MB of 1,536 MB |
| Tokens billed, those texts and three CVs | 1.50 million (estimated 1.69) |
| Load adds 3,945 vectors to the run already loaded | 27 s |
| `POST /api/cv/match`, both functions cold | 21.4 s and 23.7 s |
| The same, warm | 1.6 s |

The goal of under 10 s holds warm and fails cold. Of the 21.4 s, the api function took 12 s from the request to its first
query and 5 s for the queries (2.2 s of it full text on cold pages). A cold instance that started more than four minutes
after a load had ended showed the same 12 s, so a load in progress does not explain it.

**Changes made from these measurements** (CPU to the first match, one laptop core, local Postgres):

| Build | CPU of the first request | Its time |
| --- | ---: | ---: |
| As deployed (compiled while running) | 1.9–2.6 s | 2.4–7.6 s |
| ReadyToRun, no tiered PGO | 0.8–1.1 s | 1.2–1.7 s |
| The same, with a warm-up match during start-up | 0.25–0.33 s | 0.4–0.8 s |

The warm-up moves the work into Lambda's start phase, which gets more CPU. Memory goes from 1,024 to 1,769 MB (one whole
vCPU), and the CV page wakes its function when it opens.

**Measured on AWS after the change** (30 Nov 2026, 07:58 UTC, 3,945 vectors):

| Request | Before | After |
| --- | ---: | ---: |
| Both functions cold, file sent without opening the page first | 21.4 s, 23.7 s | 11.7 s |
| Warm | 1.6 s | 4.6 s (another CV) |

The goal is still missed cold. The warm-up reached its first query only after 6 s of the start phase and stopped at its 7 s
limit, which compiling alone does not explain (1.5 s on a laptop core): what it waits for is not known yet. The slow warm
request spent 3.9 s in the full-text query, whose time depends on how many postings name the CV's skills and on
which pages the 1 GB database holds in memory.

**The full-text query, local, 9,047 postings.** For common skills Postgres scanned the table and unpacked every search
vector; through the GIN index it reads only the matching ones, and the 50 results are the same in the same order:

| CV skills | Pages, as planned | Pages, GIN index |
| --- | ---: | ---: |
| Machine learning (10 skills, 3,364 matches) | 44,504 | 13,071 |
| C++, C#, .NET, SQL (2,453 matches) | 41,294 | 9,771 |
| Frontend (6 skills, 1,068 matches) | 4,555 (already the index) | 4,555 |

**On AWS with the index and the keep-warm schedule** (30 Nov 2026, 08:30 UTC): two CVs in 2.1 s and 2.4 s; the machine
learning CV that took 4.6 s takes 2.4 s. `/api/jobs?q=python` 0.9 s, then 0.3 s. A cold start still needs 8.3 s of start
phase: model 0.4 s, IAM token 0.1 to 0.2 s, and **5.3 s until the connection was open**. The first suspect, Npgsql 10
trying Kerberos encryption before TLS, was wrong: with it switched off (09:19 UTC) the connection took 6.3 s. The database
swaps about 350 MB of its 1 GB, and every IAM login goes through RDS's own proxy process; neither is shown to be the
cause. The keep-warm schedule hides it from visitors, except on the first request after a deployment and when a second
instance starts.

Rejected: ranking only the 300 to 1,000 postings that share most skills. No faster in memory, and for the C++/.NET
skills only 4 to 6 of the first ten results remained.

## CV matching, local, 29 Nov 2026

Setup: laptop, Postgres 16 with pgvector 0.8.0 in Docker, 9,047 real postings of 26 Nov 2026, Release build. Bedrock
was replaced by a local stand-in, so model latency is not included and the vectors say nothing about quality.

| Step | Result |
| --- | --- |
| .NET skill matcher against Gold, 1,000 postings | 0 disagreements, 1.2 s |
| Embedding texts | 8,220 distinct, about 4.15 million tokens (four characters a token) |
| Embeddings file, 9,047 dense vectors | 34 MB |
| Load writes 9,047 sparse vectors into the HNSW index | 37–43 s |
| The same with dense vectors, Postgres limited to 2 CPUs and 1 GB | 95 s |
| Load again, nothing changed | 3–4 s, 0 vectors written |
| `POST /api/cv/match`, first request after start / warm | 2.5 s / 70–250 ms |

**Changes made from these measurements.** Vectors are written in batches of 1,000 so no single statement nears the
300 s command timeout, and the load function's timeout goes from 300 to 600 s. The account's quota (300,000 tokens a
minute) makes the first embedding of all postings at least 14 minutes, longer than one export may run, so the export
paces its calls and continues on the next run.

## API, 27 Nov 2026

Setup: the same stack, API in Release on `127.0.0.1`, Redis cache. Each endpoint: Redis flushed,
one cold request, then 50 sequential warm requests from a .NET `HttpClient` on the same machine.
The process was warmed on `/health` first; the very first trends request after start-up took 2.8 s
(EF Core query compilation and the first Redis connection).

| Request | Cold (miss) | Warm median | Warm p95 |
| --- | ---: | ---: | ---: |
| `GET /api/trends?top=20` | 24 ms | 6.6 ms (hit) | 14 ms |
| `GET /api/trends?role=data-engineer&top=20` | 52 ms | 7.6 ms (hit) | 29 ms |
| `GET /api/trends/salary?currency=USD` | 25 ms | 5.8 ms (hit) | 30 ms |
| `GET /api/jobs?q=kafka` (not cached) | 151 ms | 16 ms | 39 ms |
| `GET /api/jobs?q=data engineer&remote=true&skill=python` (not cached) | 345 ms | 38 ms | 89 ms |

SQL alone, `EXPLAIN ANALYZE` in Postgres:

| Query | Plan | Execution |
| --- | --- | ---: |
| Top 20 skills of the latest day, all roles (goal < 50 ms) | Index scans on `trend_snapshots` | 0.24 ms |
| Full-text search for "kafka", first page | Bitmap scan on the GIN index, 182 matches | 3.1 ms |

The goal of under 50 ms is met by the SQL with a wide margin; the cache matters for the API's own
overhead, not for the database.
